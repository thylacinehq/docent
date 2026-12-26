using System.Globalization;
using System.Text.RegularExpressions;
using Docent.Core;
using Npgsql;

namespace Docent.Postgres;

/// <summary>An object the catalog left out, so queries naming it are rejected. For the operator, not the AI.</summary>
public sealed record ExcludedObject(TableName Name, string Reason);

/// <summary>A snapshot taken at load time. Queries on anything changed since are refused until a reload.</summary>
public sealed partial class PostgresCatalog : ICatalog
{
    private readonly Dictionary<TableName, CatalogObject> _objects;

    private readonly string _connectionString;
    private readonly SchemaSnapshot _snapshot;

    private PostgresCatalog(IReadOnlyList<CatalogObject> all, IReadOnlyList<ExcludedObject> excluded,
        string connectionString, SchemaSnapshot snapshot)
    {
        _connectionString = connectionString;
        _snapshot = snapshot;
        All = all;
        Excluded = excluded;
        _objects = all.ToDictionary(o => o.Name);
    }

    public IReadOnlyList<CatalogObject> All { get; }
    public IReadOnlyList<ExcludedObject> Excluded { get; }
    public CatalogObject? Find(TableName name) => _objects.GetValueOrDefault(name);

    private sealed record Relation(uint Id, TableName Name, char Kind, bool System, bool Selectable);
    private sealed record Column(uint Table, short Number, string Name, string Quoted, bool Generated, string? Expression);
    private sealed record Function(string Name, bool Trusted);

    private sealed class Unresolved(string reason) : Exception(reason);

    // Fields of a stored view query that name a relation, a function or an operator.
    [GeneratedRegex(@":relid (\d+)")]
    private static partial Regex RelationIds();

    [GeneratedRegex(@":(?:funcid|aggfnoid|winfnoid) (\d+)")]
    private static partial Regex FunctionIds();

    [GeneratedRegex(@":opno (\d+)|:opnos \(o ([\d ]+)\)")]
    private static partial Regex OperatorIds();

    // Built-in functions that take SQL or a relation as a value, so what they read leaves no dependency.
    [GeneratedRegex("^((query|table|schema|database|cursor)_to_xml|ts_stat$|ts_rewrite$|dblink|lo_|pg_read_|pg_ls_|set_config$)")]
    private static partial Regex ReadsAnything();

    public static async Task<PostgresCatalog> LoadAsync(string connectionString, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(Sql.Settings(connectionString).ConnectionString);
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        // An empty search_path makes pg_get_viewdef and pg_get_expr write every name with its schema.
        await connection.ExecuteAsync("SET TRANSACTION READ ONLY; SET LOCAL search_path = ''", ct);

        static uint Id(NpgsqlDataReader r, int i) => r.GetFieldValue<uint>(i);

        // Read first: a change made while the rest is loading then shows as a change.
        var shapes = await ShapesAsync(connection, null, ct);

        var relations = (await connection.ReadAsync("""
            SELECT k.oid, n.nspname::text, k.relname::text, k.relkind::text,
                   n.nspname IN ('pg_catalog', 'information_schema') OR n.nspname ~ '^pg_',
                   pg_catalog.has_schema_privilege(n.oid, 'USAGE') AND
                   -- A denied column leaves no table-wide right, though other columns can still be read.
                   CASE WHEN k.relkind IN ('r', 'p') THEN pg_catalog.has_any_column_privilege(k.oid, 'SELECT')
                        ELSE pg_catalog.has_table_privilege(k.oid, 'SELECT') END
            FROM pg_catalog.pg_class k JOIN pg_catalog.pg_namespace n ON n.oid = k.relnamespace
            WHERE k.relkind IN ('r', 'p', 'v', 'm', 'f')
            """,
            r => new Relation(Id(r, 0), new(r.GetString(1), r.GetString(2)), r.GetString(3)[0], r.GetBoolean(4),
                r.GetBoolean(5)), ct)).ToDictionary(r => r.Id);

        var columns = (await connection.ReadAsync("""
            SELECT a.attrelid, a.attnum, a.attname::text, pg_catalog.quote_ident(a.attname), a.attgenerated <> '',
                   pg_catalog.pg_get_expr(f.adbin, f.adrelid)
            FROM pg_catalog.pg_attribute a
            LEFT JOIN pg_catalog.pg_attrdef f ON f.adrelid = a.attrelid AND f.adnum = a.attnum AND a.attgenerated <> ''
            WHERE a.attnum > 0 AND NOT a.attisdropped
            ORDER BY a.attrelid, a.attnum
            """,
            r => new Column(Id(r, 0), r.GetInt16(1), r.GetString(2), r.GetString(3), r.GetBoolean(4),
                r.IsDBNull(5) ? null : r.GetString(5)), ct)).ToLookup(c => c.Table);

        var generatedReads = (await connection.ReadAsync("""
            SELECT f.adrelid, f.adnum, d.refobjsubid
            FROM pg_catalog.pg_attrdef f
            JOIN pg_catalog.pg_depend d
              ON (d.classid = 'pg_catalog.pg_attrdef'::pg_catalog.regclass AND d.objid = f.oid)
              OR (d.classid = 'pg_catalog.pg_class'::pg_catalog.regclass AND d.objid = f.adrelid AND d.objsubid = f.adnum)
            WHERE d.refclassid = 'pg_catalog.pg_class'::pg_catalog.regclass AND d.refobjid = f.adrelid
              AND d.refobjsubid > 0 AND d.refobjsubid <> f.adnum
            """,
            r => (Table: Id(r, 0), Number: r.GetInt16(1), Reads: r.GetInt32(2)), ct))
            .ToLookup(d => (d.Table, d.Number), d => d.Reads);

        var inherits = await connection.ReadAsync("SELECT inhrelid, inhparent FROM pg_catalog.pg_inherits",
            r => (Child: Id(r, 0), Parent: Id(r, 1)), ct);
        var children = inherits.ToLookup(i => i.Parent, i => i.Child);
        var isChild = inherits.Select(i => i.Child).ToHashSet();

        // What the stored query names, and what the dependency catalog says it reads. Either alone can miss:
        // system objects have no dependency rows.
        var views = (await connection.ReadAsync("""
            SELECT r.ev_class, r.ev_action::text, pg_catalog.pg_get_viewdef(r.ev_class),
                   ARRAY(SELECT d.refobjid FROM pg_catalog.pg_depend d
                         WHERE d.classid = 'pg_catalog.pg_rewrite'::pg_catalog.regclass AND d.objid = r.oid
                           AND d.refclassid = 'pg_catalog.pg_class'::pg_catalog.regclass AND d.refobjid <> r.ev_class)
            FROM pg_catalog.pg_rewrite r JOIN pg_catalog.pg_class k ON k.oid = r.ev_class
            WHERE k.relkind IN ('v', 'm') AND r.ev_type = '1'
            """,
            r => (Id: Id(r, 0), Tree: r.GetString(1), Text: r.IsDBNull(2) ? null : r.GetString(2),
                Reads: r.GetFieldValue<uint[]>(3)), ct)).ToDictionary(v => v.Id);

        var functions = (await connection.ReadAsync("""
            SELECT p.oid, p.proname::text,
                   p.oid < 16384 OR EXISTS (SELECT 1 FROM pg_catalog.pg_depend d WHERE d.deptype = 'e'
                       AND d.classid = 'pg_catalog.pg_proc'::pg_catalog.regclass AND d.objid = p.oid)
            FROM pg_catalog.pg_proc p
            """, r => (Id: Id(r, 0), Function: new Function(r.GetString(1), r.GetBoolean(2))), ct))
            .ToDictionary(f => f.Id, f => f.Function);

        var operators = (await connection.ReadAsync(
            "SELECT oid, oprcode::pg_catalog.oid FROM pg_catalog.pg_operator",
            r => (Id: Id(r, 0), Code: Id(r, 1)), ct)).ToDictionary(o => o.Id, o => o.Code);

        // What orders rows now that the runner turns index scans off: the key a table was clustered on, and
        // partition keys.
        var ordering = (await connection.ReadAsync($"""
            SELECT k.table_id, a.attname::text FROM ({OrderingColumns}) k
            JOIN pg_catalog.pg_attribute a ON a.attrelid = k.table_id AND a.attnum = k.number
            """, r => (Id: Id(r, 0), Name: r.GetString(1)), ct)).ToLookup(k => k.Id, k => k.Name);

        await transaction.RollbackAsync(ct);

        // Quoted names can differ only by case, which the gate cannot tell apart.
        var ambiguous = relations.Values.GroupBy(r => r.Name).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        var resolved = new Dictionary<uint, IReadOnlyList<TableName>>();
        var visiting = new HashSet<uint>();

        static IEnumerable<uint> Ids(Regex pattern, string tree) => pattern.Matches(tree)
            .SelectMany(m => m.Groups.Cast<Group>().Skip(1).Where(g => g.Success))
            .SelectMany(g => g.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Select(v => uint.Parse(v, CultureInfo.InvariantCulture))
            .Where(v => v != 0);

        void CheckFunctions(string tree)
        {
            var called = Ids(FunctionIds(), tree).Concat(Ids(OperatorIds(), tree).Select(o =>
                operators.TryGetValue(o, out var code) ? code : throw new Unresolved("it uses an unknown operator")));
            foreach (var id in called)
            {
                if (!functions.TryGetValue(id, out var function)) throw new Unresolved("it calls an unknown function");
                if (!function.Trusted)
                    throw new Unresolved($"it calls the user function {function.Name}, which may read any table");
                if (ReadsAnything().IsMatch(function.Name))
                    throw new Unresolved($"it calls {function.Name}, which can read what the view does not name");
            }
        }

        // The table and every table whose rows it shows.
        IEnumerable<uint> WithChildren(uint id) => children[id].SelectMany(WithChildren).Prepend(id);

        IReadOnlyList<TableName> Expand(uint id)
        {
            if (resolved.TryGetValue(id, out var known)) return known;
            var o = relations.GetValueOrDefault(id) ?? throw new Unresolved("it reads an object that is not visible");
            if (o.System) throw new Unresolved("it reads system catalogs");
            if (!visiting.Add(id)) throw new Unresolved("its references are circular");
            try
            {
                var tables = new HashSet<TableName>();
                switch (o.Kind)
                {
                    case 'r' or 'p':
                        foreach (var table in WithChildren(id))
                        {
                            var child = relations.GetValueOrDefault(table);
                            if (child is null || child.Kind == 'f') throw new Unresolved("part of it is a foreign table");
                            tables.Add(child.Name);
                        }
                        break;

                    case 'v' or 'm':
                        if (!views.TryGetValue(id, out var view)) throw new Unresolved("its query is not visible");
                        CheckFunctions(view.Tree);
                        foreach (var read in Ids(RelationIds(), view.Tree).Concat(view.Reads).Distinct())
                        {
                            if (read == id) continue;
                            // A rule written for the parent would not follow a view that goes to the child.
                            if (isChild.Contains(read)) throw new Unresolved("it reads a partition or child table directly");
                            // Sequences and the like are not in the list and hold no business data.
                            if (relations.ContainsKey(read)) tables.UnionWith(Expand(read));
                            else throw new Unresolved("it reads something that is not a table or view");
                        }
                        if (tables.Count == 0) throw new Unresolved("no base table could be found for it");
                        break;

                    default:
                        throw new Unresolved("it is, or reads, a foreign table");
                }

                // A view the gate cannot look up still has to be named, so a rule written for it is not lost.
                if (o.Kind is 'v' or 'm' && (!o.Selectable || ambiguous.Contains(o.Name))) tables.Add(o.Name);
                return resolved[id] = [.. tables];
            }
            finally
            {
                visiting.Remove(id);
            }
        }

        ComputedColumn Computed(Column column)
        {
            var others = columns[column.Table].Where(c => c.Number != column.Number).ToList();
            if (column.Expression is null) return new(column.Name, [.. others.Select(c => c.Name)], false);
            var numbers = generatedReads[(column.Table, column.Number)].ToHashSet();
            var reads = others.Where(c => numbers.Contains(c.Number)).ToList();
            var plain = reads.Count == 1 && column.Expression == reads[0].Quoted;
            return new(column.Name, [.. reads.Select(c => c.Name)], plain);
        }

        // pg_catalog is searched before search_path, so the server would read the system one for a bare name.
        var systemNames = relations.Values.Where(r => r.Name.Schema == "pg_catalog").Select(r => r.Name.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var all = new List<CatalogObject>();
        var excluded = new List<ExcludedObject>();
        foreach (var group in relations.Values.Where(r => !r.System).GroupBy(r => r.Name))
        {
            var o = group.First();
            var names = columns[o.Id].Select(c => c.Name).ToList();
            string? reason =
                ambiguous.Contains(o.Name) ? "another object differs from it only by case"
                : o.Name.Schema.Equals("public", StringComparison.OrdinalIgnoreCase) && systemNames.Contains(o.Name.Name)
                    ? "a system relation has the same name"
                : !o.Selectable ? "the login has no SELECT permission on it"
                : isChild.Contains(o.Id) ? "it is a partition or child table; query its parent"
                : names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Count
                    ? "two of its columns differ only by case"
                : null;
            if (reason is not null)
            {
                excluded.Add(new(o.Name, reason));
                continue;
            }

            try
            {
                var isView = o.Kind is 'v' or 'm';
                all.Add(new(o.Name, isView ? ObjectKind.View : ObjectKind.Table, names, Expand(o.Id))
                {
                    Definition = isView && views[o.Id].Text is { } text
                        ? $"CREATE VIEW {Sql.Name(o.Name.Schema)}.{Sql.Name(o.Name.Name)} AS\n{text}"
                        : null,
                    Computed = [.. columns[o.Id].Where(c => c.Generated).Select(Computed)],
                    IndexKeys = [.. Expand(o.Id).SelectMany(t => relations.Values.Where(r => r.Name == t)
                        .SelectMany(r => ordering[r.Id]).Select(c => new ColumnName(t, c)))],
                });
            }
            catch (Unresolved e)
            {
                excluded.Add(new(o.Name, e.Message));
            }
        }

        // Every view in between too: any of them can be replaced to return another column under the same name.
        IReadOnlyList<TableName> Through(uint id)
        {
            var seen = new HashSet<uint>();
            var left = new Stack<uint>([id]);
            while (left.TryPop(out var next))
            {
                if (!relations.ContainsKey(next) || !seen.Add(next) || !views.TryGetValue(next, out var view)) continue;
                foreach (var read in Ids(RelationIds(), view.Tree).Concat(view.Reads)) left.Push(read);
            }
            return [.. seen.Select(i => relations[i].Name).Distinct()];
        }

        var reads = relations.Values.Where(r => !r.System).GroupBy(r => r.Name)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<TableName>)[.. g.SelectMany(r => Through(r.Id)).Distinct()]);

        return new(
            [.. all.OrderBy(o => o.Name.ToString(), StringComparer.OrdinalIgnoreCase)],
            [.. excluded.OrderBy(o => o.Name.ToString(), StringComparer.OrdinalIgnoreCase)],
            connectionString, new SchemaSnapshot(shapes, reads));
    }

    public async Task<bool> IsCurrentAsync(IReadOnlyList<TableName> tables, CancellationToken ct)
    {
        if (tables.Count == 0) return true;
        var names = _snapshot.Behind(tables);
        await using var connection = new NpgsqlConnection(Sql.Settings(_connectionString).ConnectionString);
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        // The same empty search_path as at load, so that view text is written the same way.
        await connection.ExecuteAsync("SET TRANSACTION READ ONLY; SET LOCAL search_path = ''; SET LOCAL lock_timeout = 3000", ct);
        var now = await ShapesAsync(connection, names, ct);
        await transaction.RollbackAsync(ct);
        return _snapshot.Matches(names, now);
    }

    private const string OrderingColumns = """
        SELECT i.indrelid AS table_id, pg_catalog.unnest(i.indkey::pg_catalog.int2[]) AS number
        FROM pg_catalog.pg_index i WHERE i.indisclustered
        UNION SELECT p.partrelid, pg_catalog.unnest(p.partattrs::pg_catalog.int2[]) FROM pg_catalog.pg_partitioned_table p
        """;

    /// <summary>The columns and view text of the named relations, or of all of them.</summary>
    private static async Task<Dictionary<TableName, string>> ShapesAsync(
        NpgsqlConnection connection, IReadOnlyList<TableName>? names, CancellationToken ct)
    {
        var filter = names is null ? "" : " AND (n.nspname, k.relname) IN (SELECT * FROM unnest($1, $2))";

        async Task<List<(TableName, object?[])>> Read(string select, string joins, string order)
        {
            await using var command = new NpgsqlCommand($"""
                SELECT n.nspname::text, k.relname::text, {select}
                FROM pg_catalog.pg_class k JOIN pg_catalog.pg_namespace n ON n.oid = k.relnamespace
                {joins}
                WHERE k.relkind IN ('r', 'p', 'v', 'm', 'f')
                  AND n.nspname <> 'information_schema' AND n.nspname !~ '^pg_'{filter}
                ORDER BY k.oid{order}
                """, connection) { CommandTimeout = 120 };
            if (names is not null)
            {
                command.Parameters.Add(new NpgsqlParameter { Value = names.Select(t => t.Schema).ToArray() });
                command.Parameters.Add(new NpgsqlParameter { Value = names.Select(t => t.Name).ToArray() });
            }
            await using var reader = await command.ExecuteReaderAsync(ct);
            var rows = new List<(TableName, object?[])>();
            while (await reader.ReadAsync(ct))
            {
                var parts = new object?[reader.FieldCount - 2];
                for (var i = 0; i < parts.Length; i++) parts[i] = reader.GetValue(i + 2);
                rows.Add((new(reader.GetString(0), reader.GetString(1)), parts));
            }
            return rows;
        }

        var columns = await Read(
            """
            k.relkind::text, a.attnum, a.attname::text, pg_catalog.format_type(a.atttypid, a.atttypmod),
            a.attgenerated::text, pg_catalog.pg_get_expr(f.adbin, f.adrelid)
            """,
            """
            LEFT JOIN pg_catalog.pg_attribute a ON a.attrelid = k.oid AND a.attnum > 0 AND NOT a.attisdropped
            LEFT JOIN pg_catalog.pg_attrdef f ON f.adrelid = a.attrelid AND f.adnum = a.attnum AND a.attgenerated <> ''
            """, ", a.attnum");
        var views = await Read(
            "CASE WHEN k.relkind IN ('v', 'm') THEN pg_catalog.pg_get_viewdef(k.oid) END", "", "");
        var keys = await Read("o.number", $"JOIN ({OrderingColumns}) o ON o.table_id = k.oid", ", o.number");
        return SchemaSnapshot.Shapes(columns.Concat(views).Concat(keys));
    }
}
