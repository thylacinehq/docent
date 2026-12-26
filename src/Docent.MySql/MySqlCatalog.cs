using System.Text.RegularExpressions;
using Docent.Core;
using MySqlConnector;

namespace Docent.MySql;

/// <summary>An object the catalog left out, so queries naming it are rejected. For the operator, not the AI.</summary>
public sealed record ExcludedObject(TableName Name, string Reason);

/// <summary>
/// A snapshot taken at load time; queries on anything changed since are refused until a reload. A MySQL database is the schema of a
/// <see cref="TableName"/>. It holds what this login can see, so a column with no privilege at all is
/// absent; the login script grants REFERENCES on denied ones, which shows their names and no data.
/// </summary>
public sealed partial class MySqlCatalog : ICatalog
{
    private readonly Dictionary<TableName, CatalogObject> _objects;

    [GeneratedRegex(@"`((?:[^`]|``)*)`|[\w$]+")]
    private static partial Regex Word();

    [GeneratedRegex("`((?:[^`]|``)*)`")]
    private static partial Regex Quoted();

    [GeneratedRegex(@"\A\(*`(?:[^`]|``)*`\)*\z")]
    private static partial Regex OneColumn();

    private readonly string _connectionString;
    private readonly SchemaSnapshot _snapshot;

    private MySqlCatalog(IReadOnlyList<CatalogObject> all, IReadOnlyList<ExcludedObject> excluded,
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

    private sealed record DbColumn(
        TableName Table, string Name, bool Selectable, bool Invisible, string Generation, string Family);

    private sealed record DbTable(TableName Name, bool View, string Engine);

    public static async Task<MySqlCatalog> LoadAsync(string connectionString, CancellationToken ct)
    {
        await using var connection = Connections.Create(connectionString, noDatabase: true);
        await connection.OpenPlainAsync(ct);

        // Read first: a change made while the rest is loading then shows as a change.
        var shapes = await ShapesAsync(connection, null, ct);

        var tables = await connection.ReadAsync($"""
            SELECT TABLE_SCHEMA, TABLE_NAME, TABLE_TYPE, IFNULL(ENGINE, '') FROM information_schema.TABLES
            WHERE TABLE_SCHEMA NOT IN {Connections.SystemList}
            """, r => new DbTable(new(r.GetString(0), r.GetString(1)), r.GetString(2) == "VIEW", r.GetString(3)), ct);

        var columns = (await connection.ReadAsync($"""
            SELECT TABLE_SCHEMA, TABLE_NAME, COLUMN_NAME, FIND_IN_SET('select', PRIVILEGES) > 0,
                   EXTRA LIKE '%INVISIBLE%', IFNULL(GENERATION_EXPRESSION, ''),
                   -- Text types convert among themselves without error. Any other type is a family only with itself.
                   CASE WHEN DATA_TYPE IN ('char', 'varchar', 'tinytext', 'text', 'mediumtext', 'longtext') THEN 'text'
                        WHEN DATA_TYPE IN ('binary', 'varbinary', 'tinyblob', 'blob', 'mediumblob', 'longblob') THEN 'binary'
                        ELSE COLUMN_TYPE END
            FROM information_schema.COLUMNS
            WHERE TABLE_SCHEMA NOT IN {Connections.SystemList}
            ORDER BY TABLE_SCHEMA, TABLE_NAME, ORDINAL_POSITION
            """, r => new DbColumn(new(r.GetString(0), r.GetString(1)), r.GetString(2),
                Convert.ToInt32(r.GetValue(3)) == 1, Convert.ToInt32(r.GetValue(4)) == 1, r.GetString(5),
                Convert.ToString(r.GetValue(6)) ?? ""), ct))
            .ToLookup(c => c.Table);

        // What orders rows: every index, the clustered primary key among them, and partition keys.
        var indexed = await connection.ReadAsync($"""
            SELECT TABLE_SCHEMA, TABLE_NAME, COLUMN_NAME, EXPRESSION FROM information_schema.STATISTICS
            WHERE TABLE_SCHEMA NOT IN {Connections.SystemList}
            """, r => (Table: new TableName(r.GetString(0), r.GetString(1)),
                Column: r.IsDBNull(2) ? null : r.GetString(2), Expression: r.IsDBNull(3) ? null : r.GetString(3)), ct);
        var partitioned = await connection.ReadAsync($"""
            SELECT DISTINCT TABLE_SCHEMA, TABLE_NAME,
                   CONCAT_WS(' ', PARTITION_EXPRESSION, SUBPARTITION_EXPRESSION)
            FROM information_schema.PARTITIONS
            WHERE TABLE_SCHEMA NOT IN {Connections.SystemList} AND PARTITION_NAME IS NOT NULL
            """, r => (Table: new TableName(r.GetString(0), r.GetString(1)), Expression: Convert.ToString(r.GetValue(2)) ?? ""), ct);
        var keys = indexed.Where(i => i.Column is not null).Select(i => new ColumnName(i.Table, i.Column!))
            .Concat(indexed.Where(i => i.Expression is not null).SelectMany(i => Mentioned(i.Table, i.Expression!, columns[i.Table])))
            .Concat(partitioned.SelectMany(p => Mentioned(p.Table, p.Expression, columns[p.Table])))
            .Distinct().ToLookup(k => k.Table);

        var views = await Views.LoadAsync(connection, ct);
        var kinds = tables.GroupBy(t => t.Name).ToDictionary(g => g.Key, g => g.ToList());

        var all = new List<CatalogObject>();
        var excluded = new List<ExcludedObject>();

        // Null when something under the view cannot be named. Views are expanded to base tables.
        IReadOnlyList<TableName>? BaseTables(TableName name, HashSet<TableName> visiting)
        {
            if (!kinds.TryGetValue(name, out var found) || found.Count != 1) return null;
            if (!found[0].View) return Refused(found[0]) is null ? [found[0].Name] : null;
            // The views on the way down, to stop a circle. A table or view may be reached twice.
            if (!visiting.Add(name)) return null;
            var result = new HashSet<TableName>();
            foreach (var read in views.Reads(name))
            {
                if (BaseTables(read, visiting) is not { } under) return null;
                result.UnionWith(under);
            }
            visiting.Remove(name);
            return [.. result];
        }

        foreach (var (name, found) in kinds)
        {
            var table = found[0];
            var own = columns[name].ToList();
            string? reason = null;
            IReadOnlyList<TableName> bases = [name];
            if (found.Count > 1) reason = "another object differs from it only by case";
            else if (!own.Any(c => c.Selectable)) reason = "the login has no SELECT permission on it";
            else if (table.View)
            {
                reason = await views.ProblemAsync(name, ct);
                if (reason is null)
                {
                    bases = BaseTables(name, []) ?? [];
                    if (bases.Count == 0) reason = "no base table could be found for it";
                }
            }
            else reason = Refused(table);

            if (reason is not null)
            {
                excluded.Add(new(name, reason));
                continue;
            }

            // SELECT * leaves invisible columns out, so listing one would move every later column.
            all.Add(new(name, table.View ? ObjectKind.View : ObjectKind.Table,
                [.. own.Where(c => !c.Invisible).Select(c => c.Name)], bases)
            {
                Families = [.. own.Where(c => !c.Invisible).Select(c => c.Family)],
                IndexKeys = [.. bases.SelectMany(t => keys[t])],
                Definition = table.View ? views.All[name].Definition : null,
                Computed = [.. own.Where(c => c.Generation.Length > 0).Select(c => Computed(c.Name, c.Generation))],
            });
        }

        // Every view in between too: any of them can be altered to return another column under the same name.
        IReadOnlyList<TableName> Through(TableName name)
        {
            var seen = new HashSet<TableName>();
            var left = new Stack<TableName>([name]);
            while (left.TryPop(out var next))
                if (seen.Add(next))
                    foreach (var read in views.Reads(next)) left.Push(read);
            return [.. seen];
        }

        return new(
            [.. all.OrderBy(o => o.Name.ToString(), StringComparer.OrdinalIgnoreCase)],
            [.. excluded.OrderBy(o => o.Name.ToString(), StringComparer.OrdinalIgnoreCase)],
            connectionString, new SchemaSnapshot(shapes, kinds.Keys.ToDictionary(n => n, Through)));
    }

    public async Task<bool> IsCurrentAsync(IReadOnlyList<TableName> tables, CancellationToken ct)
    {
        if (tables.Count == 0) return true;
        var names = _snapshot.Behind(tables);
        await using var connection = Connections.Create(_connectionString, noDatabase: true);
        // The same sql_mode as at load, so that view text is written the same way.
        await connection.OpenPlainAsync(ct);
        await connection.ExecuteAsync("SET SESSION max_execution_time = 30000, lock_wait_timeout = 3", ct);
        return _snapshot.Matches(names, await ShapesAsync(connection, names, ct));
    }

    // The columns, view text and ordering keys of the named objects, or of all of them.
    private static async Task<Dictionary<TableName, string>> ShapesAsync(
        MySqlConnection connection, IReadOnlyList<TableName>? names, CancellationToken ct)
    {
        async Task<List<(TableName, object?[])>> Read(
            string select, string from, string order, string schema = "TABLE_SCHEMA", string table = "TABLE_NAME")
        {
            var filter = names is null ? "" : $" AND ({schema}, {table}) IN ("
                + string.Join(", ", names.Select((_, i) => $"(@s{i}, @n{i})")) + ")";
            await using var command = new MySqlCommand($"""
                SELECT {schema}, {table}, {select} FROM {from}
                WHERE {schema} NOT IN {Connections.SystemList}{filter}
                ORDER BY BINARY {schema}, BINARY {table}, {order}
                """, connection) { CommandTimeout = 120 };
            for (var i = 0; i < (names?.Count ?? 0); i++)
            {
                command.Parameters.AddWithValue($"@s{i}", names![i].Schema);
                command.Parameters.AddWithValue($"@n{i}", names[i].Name);
            }
            await using var reader = await command.ExecuteReaderAsync(ct);
            var rows = new List<(TableName, object?[])>();
            while (await reader.ReadAsync(ct))
            {
                var parts = new object?[reader.FieldCount - 2];
                for (var i = 0; i < parts.Length; i++)
                    // A byte array would otherwise be written as its type name, whatever it holds.
                    parts[i] = reader.GetValue(i + 2) is var value && value is byte[] bytes ? Convert.ToHexString(bytes) : value;
                rows.Add((new(reader.GetString(0), reader.GetString(1)), parts));
            }
            return rows;
        }

        var columns = await Read(
            "ORDINAL_POSITION, COLUMN_NAME, COLUMN_TYPE, COLLATION_NAME, EXTRA, GENERATION_EXPRESSION",
            "information_schema.COLUMNS", "ORDINAL_POSITION");
        var tables = await Read("TABLE_TYPE, ENGINE", "information_schema.TABLES", "TABLE_TYPE");
        var views = await Read("VIEW_DEFINITION, SECURITY_TYPE, DEFINER", "information_schema.VIEWS", "DEFINER");
        // A new index or partition can put rows in the order of a protected column.
        var indexes = await Read(
            "INDEX_NAME, SEQ_IN_INDEX, COLUMN_NAME, EXPRESSION", "information_schema.STATISTICS",
            "BINARY INDEX_NAME, SEQ_IN_INDEX");
        var partitions = await Read(
            "PARTITION_METHOD, PARTITION_EXPRESSION, SUBPARTITION_EXPRESSION",
            "(SELECT DISTINCT TABLE_SCHEMA, TABLE_NAME, PARTITION_METHOD, PARTITION_EXPRESSION, SUBPARTITION_EXPRESSION "
                + "FROM information_schema.PARTITIONS WHERE PARTITION_NAME IS NOT NULL) p",
            "PARTITION_EXPRESSION");
        return SchemaSnapshot.Shapes(columns.Concat(tables).Concat(views).Concat(indexes).Concat(partitions));
    }

    // Any column of the table named anywhere in the expression. More is safe, fewer is not.
    private static IEnumerable<ColumnName> Mentioned(TableName table, string expression, IEnumerable<DbColumn> columns)
    {
        var words = Word().Matches(expression).Select(m => m.Groups[1].Success
            ? m.Groups[1].Value.Replace("``", "`") : m.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return columns.Where(c => words.Contains(c.Name)).Select(c => new ColumnName(table, c.Name));
    }

    private static string? Refused(DbTable table) => table.Engine.ToUpperInvariant() switch
    {
        "FEDERATED" => "it is a federated table, which reads another server",
        "MRG_MYISAM" => "it is a MERGE table, which reads other tables without checking their privileges",
        _ => null,
    };

    // The server writes every column in the expression in backticks. Anything else in backticks, such as
    // inside a string, is listed too: more is safe, fewer is not.
    private static ComputedColumn Computed(string name, string expression)
    {
        var reads = Quoted().Matches(expression).Select(m => m.Groups[1].Value.Replace("``", "`"))
            .Where(c => !string.Equals(c, name, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return new(name, reads, reads.Count == 1 && OneColumn().IsMatch(expression));
    }
}
