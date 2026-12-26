namespace Docent.Server;

public enum Engine { SqlServer, Postgres, MySql }

/// <summary>What differs between the databases outside their own gate and runner.</summary>
public static class Engines
{
    public static Engine Parse(string value) => value switch
    {
        "sqlserver" => Engine.SqlServer,
        "postgres" => Engine.Postgres,
        "mysql" => Engine.MySql,
        _ => throw new ConfigException("engine must be sqlserver, postgres or mysql."),
    };

    public static string Key(Engine engine) => engine switch
    {
        Engine.Postgres => "postgres",
        Engine.MySql => "mysql",
        _ => "sqlserver",
    };

    public static string Name(Engine engine) => engine switch
    {
        Engine.Postgres => "PostgreSQL",
        Engine.MySql => "MySQL",
        _ => "SQL Server",
    };

    /// <summary>
    /// SQL Server's and PostgreSQL's cost units are unrelated, so each has its own default.
    /// MySQL has no such limit.
    /// </summary>
    public static int DefaultCostLimit(Engine engine) => engine switch
    {
        Engine.Postgres => 1_000_000,
        Engine.MySql => 0,
        _ => new Docent.Core.Policy().QueryCostLimit,
    };

    public static int MaxCostLimit(Engine engine) => engine == Engine.Postgres ? 2_000_000_000 : 1_000_000;

    public static string DefaultSchemas(Engine engine, string database) => engine switch
    {
        Engine.Postgres => "public",
        Engine.MySql => database,
        _ => "dbo",
    };
}
