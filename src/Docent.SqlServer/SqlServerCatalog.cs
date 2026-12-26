using System.Globalization;
using System.Text.RegularExpressions;
using Docent.Core;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace Docent.SqlServer;

/// <summary>An object the catalog left out, so queries naming it are rejected. For the operator, not the AI.</summary>
public sealed record ExcludedObject(TableName Name, string Reason);

/// <summary>A snapshot taken at load time. Queries on anything changed since are refused until a reload.</summary>
public sealed partial class SqlServerCatalog : ICatalog
{
    private readonly Dictionary<TableName, CatalogObject> _objects;

    [GeneratedRegex("^(graph_id|obj_id|from_obj_id|from_id|to_obj_id|to_id)_[0-9A-F]{32}$")]
    private static partial Regex GraphInternalColumn();

    private readonly string _connectionString;
    private readonly SchemaSnapshot _snapshot;

    private SqlServerCatalog(IReadOnlyList<CatalogObject> all, IReadOnlyList<ExcludedObject> excluded,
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

    private sealed record Column(
        int Id, string Name, bool Hidden, bool ColumnSet, string Family, bool Computed, string? Definition);

    private sealed record DbObject(int Id, TableName Name, string Type, bool Selectable, bool HistoryOrExternal, DateTime Modified);

    private sealed record Dependency(int From, bool Remote, int? To, int Class, bool Ambiguous, string Target);

    private sealed record Synonym(int Id, bool Remote, int? Target);

    private sealed class Unresolved(string reason) : Exception(reason);

    public static async Task<SqlServerCatalog> LoadAsync(string connectionString, CancellationToken ct)
    {
        await using var connection = Connections.Create(connectionString);
        await connection.OpenAsync(ct);

        // Read first: a change made while the rest is loading then shows as a change. It is also the only full
        // read of the columns (on a large schema each one takes seconds), so what is built from them below is
        // what the later checks compare against.
        var every = new List<Column>();
        var shapes = await ShapesAsync(connection, null, ct, every);

        var objects = (await connection.ReadAsync("""
            SELECT o.object_id, s.name, o.name, RTRIM(o.type),
                   -- A denied column makes the table-wide answer 0, though the other columns can still be read.
                   CASE WHEN HAS_PERMS_BY_NAME(QUOTENAME(s.name) + N'.' + QUOTENAME(o.name), 'OBJECT', 'SELECT') = 1
                          OR (o.type = 'U' AND EXISTS (SELECT 1 FROM sys.columns c WHERE c.object_id = o.object_id
                              AND HAS_PERMS_BY_NAME(QUOTENAME(s.name) + N'.' + QUOTENAME(o.name), 'OBJECT', 'SELECT',
                                  c.name, 'COLUMN') = 1))
                        THEN 1 ELSE 0 END,
                   CASE WHEN t.temporal_type = 1 OR t.is_external = 1 THEN 1 ELSE 0 END,
                   o.modify_date
            FROM sys.objects o
            JOIN sys.schemas s ON s.schema_id = o.schema_id
            LEFT JOIN sys.tables t ON t.object_id = o.object_id
            WHERE o.is_ms_shipped = 0 AND o.type IN ('U','V','SN','FN','IF','TF','FS','FT','AF','P')
            """,
            r => new DbObject(r.GetInt32(0), new TableName(r.GetString(1), r.GetString(2)), r.GetString(3),
                r.GetInt32(4) == 1, r.GetInt32(5) == 1, r.GetDateTime(6)), ct)).ToDictionary(o => o.Id);

        // SELECT * leaves hidden columns out (temporal, ledger, graph), so listing one would move
        // every later column, and with it the positions the masker is told to mask.
        var columns = every
            // Before SQL Server 2022, a view over a graph table lists the table's internal id columns
            // without marking them hidden, although SELECT * on the view leaves them out.
            .Where(c => !c.Hidden && !GraphInternalColumn().IsMatch(c.Name))
            .ToLookup(c => c.Id, c => c.Name);
        var families = every.ToDictionary(c => (c.Id, c.Name), c => c.Family);

        var indexKeys = (await connection.ReadAsync("""
            SELECT DISTINCT i.object_id, c.name
            FROM sys.indexes i
            JOIN sys.index_columns k ON k.object_id = i.object_id AND k.index_id = i.index_id
            JOIN sys.columns c ON c.object_id = k.object_id AND c.column_id = k.column_id
            WHERE i.is_disabled = 0 AND i.is_hypothetical = 0 AND (k.key_ordinal > 0 OR k.partition_ordinal > 0)
            """, r => (Id: r.GetInt32(0), Name: r.GetString(1)), ct)).ToLookup(k => k.Id, k => k.Name);
        var tableIds = objects.Values.Where(o => o.Type == "U").ToLookup(o => o.Name, o => o.Id);

        // With a column set, SELECT * returns it in place of the sparse columns, and it holds their values.
        // Listing the table without them is not enough: a name the gate cannot see here could still bind
        // to one on the server.
        var columnSetTables = every.Where(c => c.ColumnSet).Select(c => c.Id).ToHashSet();
        var allColumns = every.ToLookup(c => c.Id, c => c.Name);

        var computed = every.Where(c => c.Computed)
            .ToLookup(c => c.Id, c => Computed(c.Name, c.Definition, allColumns[c.Id]));

        // Compatibility views resolve without "sys." and leave no row in the dependency catalog.
        var compatibilityViews = (await connection.ReadAsync("""
            SELECT name FROM sys.all_objects
            WHERE schema_id = SCHEMA_ID(N'sys') AND type = 'V' AND name LIKE N'sys%' AND name NOT LIKE N'system[_]%'
            """, r => r.GetString(0), ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var definitions = (await connection.ReadAsync(
            "SELECT object_id, definition FROM sys.sql_modules",
            r => (Id: r.GetInt32(0), Text: r.IsDBNull(1) ? null : r.GetString(1)), ct))
            .ToDictionary(d => d.Id, d => d.Text);

        // In t.column.value(...) the engine files t under "database", so only a name that is a real database counts.
        // Fails without SELECT on this view, which is what we want: no dependencies, no catalog.
        var dependencies = (await connection.ReadAsync("""
            SELECT referencing_id,
                   CASE WHEN referenced_server_name IS NOT NULL
                          OR (referenced_database_name <> DB_NAME() AND DB_ID(referenced_database_name) IS NOT NULL)
                        THEN 1 ELSE 0 END,
                   referenced_id, CAST(referenced_class AS int), is_ambiguous,
                   ISNULL(referenced_schema_name + N'.', N'') + referenced_entity_name
            FROM sys.sql_expression_dependencies
            WHERE referencing_class = 1
            """,
            r => new Dependency(r.GetInt32(0), r.GetInt32(1) == 1, r.IsDBNull(2) ? null : r.GetInt32(2),
                r.GetInt32(3), r.GetBoolean(4), r.GetString(5)), ct))
            .ToLookup(d => d.From);

        var synonyms = (await connection.ReadAsync("""
            SELECT object_id,
                   CASE WHEN PARSENAME(base_object_name, 4) IS NOT NULL
                          OR (PARSENAME(base_object_name, 3) IS NOT NULL AND PARSENAME(base_object_name, 3) <> DB_NAME())
                        THEN 1 ELSE 0 END,
                   CASE WHEN PARSENAME(base_object_name, 4) IS NULL
                         AND ISNULL(PARSENAME(base_object_name, 3), DB_NAME()) = DB_NAME()
                        THEN OBJECT_ID(base_object_name) END
            FROM sys.synonyms
            """,
            r => new Synonym(r.GetInt32(0), r.GetInt32(1) == 1, r.IsDBNull(2) ? null : r.GetInt32(2)), ct))
            .ToDictionary(s => s.Id);

        // Two names that differ only by case cannot be told apart by the gate.
        var ambiguousNames = objects.Values.Where(o => o.Type is "U" or "V" or "SN").GroupBy(o => o.Name)
            .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();

        var resolved = new Dictionary<int, IReadOnlyList<TableName>>();
        var visiting = new HashSet<int>();

        string Definition(int id)
        {
            var text = definitions.GetValueOrDefault(id)
                ?? throw new Unresolved("its definition is encrypted or not visible");
            // Remote rowset functions leave no trace in the dependency catalog, so any mention is refused.
            string[] remote = ["openquery", "openrowset", "opendatasource"];
            if (remote.Any(word => text.Contains(word, StringComparison.OrdinalIgnoreCase)))
                throw new Unresolved("its definition mentions a remote rowset function");
            return text;
        }

        // Base tables read by an object. An empty list is only possible for a function.
        IReadOnlyList<TableName> Expand(int id)
        {
            if (resolved.TryGetValue(id, out var known)) return known;
            var o = objects.GetValueOrDefault(id) ?? throw new Unresolved("it reads an object that is not visible");
            if (!visiting.Add(id)) throw new Unresolved("its references are circular");
            try
            {
                var tables = new HashSet<TableName>();
                switch (o.Type)
                {
                    case "U":
                        if (o.HistoryOrExternal) throw new Unresolved("it is a temporal history or external table");
                        tables.Add(o.Name);
                        // Computed columns can call functions, which must not read other tables.
                        foreach (var d in dependencies[id])
                        {
                            if (d.To == id || d.Class is 6 or 10) continue;
                            RequireResolvable(d);
                            if (Expand(d.To!.Value).Any(t => !t.Equals(o.Name)))
                                throw new Unresolved("a computed column reads another table");
                        }
                        break;

                    case "SN":
                        var synonym = synonyms.GetValueOrDefault(id);
                        if (synonym is null || synonym.Remote || synonym.Target is null)
                            throw new Unresolved("the synonym points outside this database or to nothing");
                        if (objects.GetValueOrDefault(synonym.Target.Value)?.Type is not ("U" or "V"))
                            throw new Unresolved("the synonym does not point to a table or view");
                        tables.UnionWith(Expand(synonym.Target.Value));
                        break;

                    case "V" or "FN" or "IF" or "TF":
                        var definition = Definition(id);
                        // References to system views never show up in the dependency catalog.
                        var (star, system) = Inspect(definition, compatibilityViews);
                        if (system) throw new Unresolved("it reads system views");
                        var newest = DateTime.MinValue;
                        foreach (var d in dependencies[id])
                        {
                            if (d.Class is 6 or 10 || IsXmlMethod(d)) continue; // types, XML schema collections
                            RequireResolvable(d);
                            tables.UnionWith(Expand(d.To!.Value));
                            var modified = LastChange(d.To.Value);
                            if (modified > newest) newest = modified;
                        }
                        if (o.Type != "V")
                        {
                            if (tables.Count > 0) throw new Unresolved("it is a function that reads tables");
                        }
                        else
                        {
                            if (tables.Count == 0) throw new Unresolved("no base table could be found for it");
                            // A * view keeps its old column names after a table change, which would
                            // put the wrong name on a sensitive value.
                            if (newest > o.Modified && star)
                                throw new Unresolved("it uses * and is older than something it reads; run sp_refreshview");
                        }
                        break;

                    default:
                        throw new Unresolved("it reads a procedure or CLR object");
                }

                // A view or synonym the gate cannot look up still has to be named, so a rule written for it
                // is not lost when something else reads it. The gate then refuses what it cannot check.
                if (o.Type is "V" or "SN" && (!o.Selectable || ambiguousNames.Contains(o.Name)))
                    tables.Add(o.Name);
                return resolved[id] = [.. tables];
            }
            finally
            {
                visiting.Remove(id);
            }
        }

        // alias.column.value(...) is recorded like a call to an unknown function. Methods read no tables,
        // and a view calling a function that really is missing fails on the server anyway.
        static bool IsXmlMethod(Dependency d) =>
            d is { Ambiguous: true, To: null, Remote: false, Class: 1 }
            && d.Target.Split('.')[^1] is "value" or "query" or "exist" or "nodes";

        // A synonym's own date says nothing about changes to the table behind it.
        DateTime LastChange(int id)
        {
            var modified = objects[id].Modified;
            if (synonyms.GetValueOrDefault(id)?.Target is { } target && objects.TryGetValue(target, out var behind)
                && behind.Modified > modified)
                return behind.Modified;
            return modified;
        }

        void RequireResolvable(Dependency d)
        {
            if (d.Remote) throw new Unresolved($"it reads another database or server ({d.Target})");
            // Every schema.function() call is marked ambiguous (it could be a CLR type method),
            // so that alone is accepted when the engine did bind it to a function.
            if (d.Class != 1 || d.To is null
                || (d.Ambiguous && objects.GetValueOrDefault(d.To.Value)?.Type is not ("FN" or "IF" or "TF")))
                throw new Unresolved($"the reference to {d.Target} cannot be resolved");
        }

        var all = new List<CatalogObject>();
        var excluded = new List<ExcludedObject>();
        // In a case-sensitive database two names can differ only by case; neither can then be told apart.
        foreach (var group in objects.Values.Where(o => o.Type is "U" or "V" or "SN").GroupBy(o => o.Name))
        {
            var o = group.First();
            if (ambiguousNames.Contains(o.Name)) excluded.Add(new(o.Name, "another object differs from it only by case"));
            else if (!o.Selectable) excluded.Add(new(o.Name, "the login has no SELECT permission on it"));
            else
            {
                try
                {
                    var tables = Expand(o.Id);
                    var source = o.Type == "SN" ? synonyms[o.Id].Target!.Value : o.Id;
                    if (columnSetTables.Contains(source))
                    {
                        excluded.Add(new(o.Name, "it has a column set, whose XML holds the sparse columns' values"));
                        continue;
                    }
                    var kind = o.Type switch { "U" => ObjectKind.Table, "V" => ObjectKind.View, _ => ObjectKind.Synonym };
                    all.Add(new(o.Name, kind, [.. columns[source]], tables)
                    {
                        Definition = kind == ObjectKind.View ? definitions.GetValueOrDefault(o.Id) : null,
                        Computed = [.. computed[source]],
                        Families = [.. columns[source].Select(c => families.GetValueOrDefault((source, c)) ?? "")],
                        IndexKeys = [.. tables.SelectMany(t => tableIds[t].SelectMany(id => indexKeys[id])
                            .Select(c => new ColumnName(t, c)))],
                    });
                }
                catch (Unresolved e)
                {
                    excluded.Add(new(o.Name, e.Message));
                }
            }
        }

        // Everything an object reads through, including views and functions in between: any of them can be
        // altered to return another column under the same name.
        IReadOnlyList<TableName> Through(int id)
        {
            var seen = new HashSet<int>();
            var left = new Stack<int>([id]);
            while (left.TryPop(out var next))
            {
                if (!objects.ContainsKey(next) || !seen.Add(next)) continue;
                foreach (var d in dependencies[next])
                    if (d.Class == 1 && d.To is { } to) left.Push(to);
                if (synonyms.GetValueOrDefault(next)?.Target is { } target) left.Push(target);
            }
            return [.. seen.Select(i => objects[i].Name).Distinct()];
        }

        var reads = objects.Values.GroupBy(o => o.Name)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<TableName>)[.. g.SelectMany(o => Through(o.Id)).Distinct()]);

        return new(
            [.. all.OrderBy(o => o.Name.ToString(), StringComparer.OrdinalIgnoreCase)],
            [.. excluded.OrderBy(o => o.Name.ToString(), StringComparer.OrdinalIgnoreCase)],
            connectionString, new SchemaSnapshot(shapes, reads));
    }

    public async Task<bool> IsCurrentAsync(IReadOnlyList<TableName> tables, CancellationToken ct)
    {
        if (tables.Count == 0) return true;
        var names = _snapshot.Behind(tables);
        await using var connection = Connections.Create(_connectionString);
        await connection.OpenAsync(ct);
        var now = new Dictionary<TableName, string>();
        // A command takes about 2100 parameters.
        foreach (var batch in names.Chunk(500))
            foreach (var (name, shape) in await ShapesAsync(connection, batch, ct)) now[name] = shape;
        return _snapshot.Matches(names, now);
    }

    /// <summary>
    /// The columns and definition of the named objects, or of all of them. <paramref name="columnsRead"/> is
    /// given every column of the tables and views, in column order.
    /// </summary>
    private static async Task<Dictionary<TableName, string>> ShapesAsync(
        SqlConnection connection, TableName[]? names, CancellationToken ct, List<Column>? columnsRead = null)
    {
        var filter = names is null ? "" : " AND (" + string.Join(" OR ",
            names.Select((_, i) => $"s.name = @s{i} AND o.name = @n{i}")) + ")";

        async Task<List<(int Object, TableName Name, object?[] Parts)>> Read(string select, string joins)
        {
            await using var command = new SqlCommand($"""
                SELECT s.name, o.name, o.object_id, {select}
                FROM sys.objects o
                JOIN sys.schemas s ON s.schema_id = o.schema_id
                {joins}
                WHERE o.is_ms_shipped = 0 AND o.type IN ('U','V','SN','FN','IF','TF','FS','FT','AF','P'){filter}
                """, connection);
            for (var i = 0; i < (names?.Length ?? 0); i++)
            {
                command.Parameters.AddWithValue($"@s{i}", names![i].Schema);
                command.Parameters.AddWithValue($"@n{i}", names[i].Name);
            }
            await using var reader = await command.ExecuteReaderAsync(ct);
            var rows = new List<(int Object, int Column, TableName Name, object?[] Parts)>();
            while (await reader.ReadAsync(ct))
            {
                var parts = new object?[reader.FieldCount - 3];
                for (var i = 0; i < parts.Length; i++) parts[i] = reader.GetValue(i + 3);
                rows.Add((reader.GetInt32(2), parts[0] as int? ?? 0, new(reader.GetString(0), reader.GetString(1)), parts));
            }
            // The object id only orders the rows: a table recreated as it was is not a change.
            return [.. rows.OrderBy(r => r.Object).ThenBy(r => r.Column).Select(r => (r.Object, r.Name, r.Parts))];
        }

        var columns = await Read(
            "c.column_id, c.name, c.system_type_id, c.user_type_id, c.is_hidden, c.is_column_set, k.definition, "
            + "c.precision, c.scale, c.is_computed, TYPE_NAME(c.system_type_id), RTRIM(o.type)",
            """
            LEFT JOIN sys.columns c ON c.object_id = o.object_id
            LEFT JOIN sys.computed_columns k ON k.object_id = c.object_id AND k.column_id = c.column_id
            """);
        if (columnsRead is not null)
            foreach (var (id, _, p) in columns)
            {
                if (p[1] is not string name || p[11] is not ("U" or "V")) continue;
                // Text types convert among themselves without error. Any other type is a family only with itself,
                // size included.
                var family = p[10] as string switch
                {
                    "char" or "varchar" or "nchar" or "nvarchar" or "text" or "ntext" => "text",
                    "binary" or "varbinary" => "binary",
                    _ => string.Create(CultureInfo.InvariantCulture, $"{p[3]}:{p[7]}:{p[8]}"),
                };
                columnsRead.Add(new(id, name, p[4] is true, p[5] is true, family, p[9] is true, p[6] as string));
            }
        var definitions = await Read(
            "CAST(0 AS int), RTRIM(o.type), m.definition, y.base_object_name",
            """
            LEFT JOIN sys.sql_modules m ON m.object_id = o.object_id
            LEFT JOIN sys.synonyms y ON y.object_id = o.object_id
            """);
        // A new index can put rows in the order of a protected column.
        var keys = await Read(
            "c.column_id, c.name",
            """
            JOIN sys.columns c ON c.object_id = o.object_id AND EXISTS (SELECT 1 FROM sys.index_columns x
                JOIN sys.indexes i ON i.object_id = x.object_id AND i.index_id = x.index_id
                WHERE x.object_id = c.object_id AND x.column_id = c.column_id AND i.is_disabled = 0
                  AND i.is_hypothetical = 0 AND (x.key_ordinal > 0 OR x.partition_ordinal > 0))
            """);
        return SchemaSnapshot.Shapes(columns.Concat(definitions).Concat(keys).Select(r => (r.Name, r.Parts)));
    }

    // A computed column cannot read a column without naming it, so every name in its expression counts,
    // whatever it is there for. An expression that cannot be read counts as reading every column.
    private static ComputedColumn Computed(string name, string? definition, IEnumerable<string> columns)
    {
        var others = columns.Where(c => !string.Equals(c, name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (definition is null) return new(name, others, false);
        var tokens = new TSql170Parser(initialQuotedIdentifiers: true)
            .GetTokenStream(new StringReader(definition), out var errors);
        if (errors.Count > 0) return new(name, others, false);

        var words = tokens.Where(t => t.TokenType is not (TSqlTokenType.WhiteSpace or TSqlTokenType.LeftParenthesis
            or TSqlTokenType.RightParenthesis or TSqlTokenType.EndOfFile)).ToList();
        var named = words.Where(t => t.TokenType is not (TSqlTokenType.AsciiStringLiteral or TSqlTokenType.UnicodeStringLiteral))
            .Select(t => t.TokenType == TSqlTokenType.QuotedIdentifier ? Identifier.DecodeIdentifier(t.Text, out _) : t.Text)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var reads = others.Where(named.Contains).ToList();
        var plain = reads.Count == 1
            && words is [{ TokenType: TSqlTokenType.Identifier or TSqlTokenType.QuotedIdentifier }];
        return new(name, reads, plain);
    }

    // Text that does not parse counts as both, so the view is left out.
    private static (bool Star, bool SystemViews) Inspect(string definition, IReadOnlySet<string> compatibilityViews)
    {
        var fragment = new TSql170Parser(initialQuotedIdentifiers: true)
            .Parse(new StringReader(definition), out var errors);
        if (errors.Count > 0) return (true, true);
        var visitor = new ModuleVisitor(compatibilityViews);
        fragment.Accept(visitor);
        return (visitor.Star, visitor.SystemViews);
    }

    private sealed class ModuleVisitor(IReadOnlySet<string> compatibilityViews) : TSqlFragmentVisitor
    {
        public bool Star { get; private set; }
        public bool SystemViews { get; private set; }

        public override void Visit(SelectStarExpression node) => Star = true;

        public override void Visit(NamedTableReference node)
        {
            var schema = node.SchemaObject.SchemaIdentifier?.Value;
            if (IsSystem(schema)
                || ((schema is null or "" || string.Equals(schema, "dbo", StringComparison.OrdinalIgnoreCase))
                    && compatibilityViews.Contains(node.SchemaObject.BaseIdentifier.Value.TrimEnd())))
                SystemViews = true;
        }

        public override void Visit(SchemaObjectFunctionTableReference node)
        {
            if (IsSystem(node.SchemaObject.SchemaIdentifier?.Value)) SystemViews = true;
        }

        // The old ::fn_name() form.
        public override void Visit(BuiltInFunctionTableReference node) => SystemViews = true;

        private static bool IsSystem(string? schema) =>
            string.Equals(schema, "sys", StringComparison.OrdinalIgnoreCase)
            || string.Equals(schema, "INFORMATION_SCHEMA", StringComparison.OrdinalIgnoreCase);
    }
}
