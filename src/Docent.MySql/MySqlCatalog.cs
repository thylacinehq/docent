using System.Text.RegularExpressions;
using Docent.Core;

namespace Docent.MySql;

/// <summary>An object the catalog left out, so queries naming it are rejected. For the operator, not the AI.</summary>
public sealed record ExcludedObject(TableName Name, string Reason);

/// <summary>
/// A snapshot taken at load time. Reload after schema changes. A MySQL database is the schema of a
/// <see cref="TableName"/>. It holds what this login can see, so a column with no privilege at all is
/// absent; the login script grants REFERENCES on denied ones, which shows their names and no data.
/// </summary>
public sealed partial class MySqlCatalog : ICatalog
{
    private readonly Dictionary<TableName, CatalogObject> _objects;

    [GeneratedRegex("`((?:[^`]|``)*)`")]
    private static partial Regex Quoted();

    [GeneratedRegex(@"\A\(*`(?:[^`]|``)*`\)*\z")]
    private static partial Regex OneColumn();

    private MySqlCatalog(IReadOnlyList<CatalogObject> all, IReadOnlyList<ExcludedObject> excluded)
    {
        All = all;
        Excluded = excluded;
        _objects = all.ToDictionary(o => o.Name);
    }

    public IReadOnlyList<CatalogObject> All { get; }
    public IReadOnlyList<ExcludedObject> Excluded { get; }
    public CatalogObject? Find(TableName name) => _objects.GetValueOrDefault(name);

    private sealed record DbColumn(TableName Table, string Name, bool Selectable, bool Invisible, string Generation);

    private sealed record DbTable(TableName Name, bool View, string Engine);

    public static async Task<MySqlCatalog> LoadAsync(string connectionString, CancellationToken ct)
    {
        await using var connection = Connections.Create(connectionString, noDatabase: true);
        await connection.OpenPlainAsync(ct);

        var tables = await connection.ReadAsync($"""
            SELECT TABLE_SCHEMA, TABLE_NAME, TABLE_TYPE, IFNULL(ENGINE, '') FROM information_schema.TABLES
            WHERE TABLE_SCHEMA NOT IN {Connections.SystemList}
            """, r => new DbTable(new(r.GetString(0), r.GetString(1)), r.GetString(2) == "VIEW", r.GetString(3)), ct);

        var columns = (await connection.ReadAsync($"""
            SELECT TABLE_SCHEMA, TABLE_NAME, COLUMN_NAME, FIND_IN_SET('select', PRIVILEGES) > 0,
                   EXTRA LIKE '%INVISIBLE%', IFNULL(GENERATION_EXPRESSION, '')
            FROM information_schema.COLUMNS
            WHERE TABLE_SCHEMA NOT IN {Connections.SystemList}
            ORDER BY TABLE_SCHEMA, TABLE_NAME, ORDINAL_POSITION
            """, r => new DbColumn(new(r.GetString(0), r.GetString(1)), r.GetString(2),
                Convert.ToInt32(r.GetValue(3)) == 1, Convert.ToInt32(r.GetValue(4)) == 1, r.GetString(5)), ct))
            .ToLookup(c => c.Table);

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
                Definition = table.View ? views.All[name].Definition : null,
                Computed = [.. own.Where(c => c.Generation.Length > 0).Select(c => Computed(c.Name, c.Generation))],
            });
        }

        return new(
            [.. all.OrderBy(o => o.Name.ToString(), StringComparer.OrdinalIgnoreCase)],
            [.. excluded.OrderBy(o => o.Name.ToString(), StringComparer.OrdinalIgnoreCase)]);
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
