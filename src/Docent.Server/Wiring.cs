using Docent.Gate;
using Docent.SqlServer;

namespace Docent.Server;

/// <summary>The only file that names the concrete gate and SQL Server classes.</summary>
internal static class Wiring
{
    public static Components Create() => new(
        new QueryGate(),
        new ResultMasker(),
        (connection, policy) => new SqlServerPreflight(connection, policy),
        async (connection, ct) =>
        {
            var catalog = await SqlServerCatalog.LoadAsync(connection, ct);
            return new LoadedCatalog(catalog, [.. catalog.Excluded.Select(e => (e.Name, e.Reason))]);
        },
        connection => new SqlServerQueryRunner(connection),
        (database, login, schemas, policy) =>
            LeastPrivilegeScript.For(database, login, schemas, policy.DenyTables, policy.DenyColumns),
        [.. ResultMasker.DefaultPacks.Keys]);
}
