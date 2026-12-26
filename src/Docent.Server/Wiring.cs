using Docent.Core;
using Docent.Gate;
using Docent.MySql;
using Docent.MySql.Gate;
using Docent.Postgres;
using Docent.Postgres.Gate;
using Docent.SqlServer;

namespace Docent.Server;

/// <summary>The only file that names the concrete gate and database classes.</summary>
internal static class Wiring
{
    public static Components Create(Engine engine) => engine switch
    {
        Engine.SqlServer => Parts(
            new QueryGate(),
            (connection, policy) => new SqlServerPreflight(connection, policy),
            async (connection, ct) =>
            {
                var catalog = await SqlServerCatalog.LoadAsync(connection, ct);
                return new LoadedCatalog(catalog, [.. catalog.Excluded.Select(e => (e.Name, e.Reason))]);
            },
            connection => new SqlServerQueryRunner(connection),
            (database, login, schemas, policy) =>
                SqlServer.LeastPrivilegeScript.For(database, login, schemas, policy.DenyTables, policy.DenyColumns)),
        Engine.Postgres => Parts(
            new PostgresQueryGate(),
            (connection, policy) => new PostgresPreflight(connection, policy),
            async (connection, ct) =>
            {
                var catalog = await PostgresCatalog.LoadAsync(connection, ct);
                return new LoadedCatalog(catalog, [.. catalog.Excluded.Select(e => (e.Name, e.Reason))]);
            },
            connection => new PostgresQueryRunner(connection),
            (database, login, schemas, policy) =>
                PostgresLoginScript.For(database, login, schemas, policy.DenyTables, policy.DenyColumns)),
        // No default database: every table is written with its database, as list_tables gives it.
        Engine.MySql => Parts(
            new MySqlQueryGate(),
            (connection, policy) => new MySqlPreflight(connection, policy),
            async (connection, ct) =>
            {
                var catalog = await MySqlCatalog.LoadAsync(connection, ct);
                return new LoadedCatalog(catalog, [.. catalog.Excluded.Select(e => (e.Name, e.Reason))]);
            },
            connection => new MySqlQueryRunner(connection),
            (database, login, schemas, policy) => MySql.LeastPrivilegeScript.For(
                database, login, schemas, policy.DenyTables, policy.DenyColumns)),
        _ => throw new ConfigException($"Unknown engine {engine}."),
    };

    private static Components Parts(
        IQueryGate gate,
        Func<string, Policy, IPreflight> preflight,
        Func<string, CancellationToken, Task<LoadedCatalog>> catalog,
        Func<string, IQueryRunner> runner,
        Func<string, string, IReadOnlyList<string>, Policy, string> script) =>
        new(gate, new ResultMasker(), preflight, catalog, runner, script, [.. ResultMasker.DefaultPacks.Keys]);
}
