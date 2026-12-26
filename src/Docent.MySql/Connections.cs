using MySqlConnector;

namespace Docent.MySql;

internal static class Connections
{
    public static readonly string[] SystemDatabases = ["mysql", "information_schema", "performance_schema", "sys"];

    public const string SystemList = "('mysql', 'information_schema', 'performance_schema', 'sys')";

    /// <summary>
    /// The operator's connection string with every option that matters here fixed. No pooling, so no session
    /// setting, user variable or named lock outlives the call that made it.
    /// </summary>
    public static MySqlConnectionStringBuilder Settings(string connectionString) => new(connectionString)
    {
        ApplicationName = "Docent",
        Pooling = false,
        AutoEnlist = false,
        PersistSecurityInfo = false,
        AllowLoadLocalInfile = false,
        // Fixed statements here use @variables. SQL from the caller only ever travels as a parameter value.
        AllowUserVariables = true,
        // CHAR(36) read as a Guid would get past the masker, which scans text.
        GuidFormat = MySqlGuidFormat.None,
        AllowZeroDateTime = true,
        ConvertZeroDateTime = false,
        TreatTinyAsBoolean = false,
        CancellationTimeout = 2,
    };

    public static MySqlConnection Create(string connectionString, bool noDatabase = false)
    {
        var settings = Settings(connectionString);
        if (noDatabase) settings.Database = "";
        return new MySqlConnection(settings.ConnectionString);
    }

    /// <summary>
    /// Opens with a known sql_mode: under ANSI_QUOTES, SHOW GRANTS and SHOW CREATE VIEW quote differently.
    /// </summary>
    public static async Task OpenPlainAsync(this MySqlConnection connection, CancellationToken ct)
    {
        await connection.OpenAsync(ct);
        await connection.ExecuteAsync($"SET SESSION sql_mode = '{MySqlQueryRunner.SqlMode}'", ct);
    }

    public static async Task<List<T>> ReadAsync<T>(
        this MySqlConnection connection, string sql, Func<MySqlDataReader, T> map, CancellationToken ct)
    {
        await using var command = new MySqlCommand(sql, connection) { CommandTimeout = 120 };
        await using var reader = await command.ExecuteReaderAsync(ct);
        var rows = new List<T>();
        while (await reader.ReadAsync(ct)) rows.Add(map(reader));
        return rows;
    }

    public static async Task ExecuteAsync(this MySqlConnection connection, string sql, CancellationToken ct)
    {
        await using var command = new MySqlCommand(sql, connection) { CommandTimeout = 120 };
        await command.ExecuteNonQueryAsync(ct);
    }

    public static string Quote(string identifier) => "`" + identifier.Replace("`", "``") + "`";

    public static string Quote(string database, string name) => Quote(database) + "." + Quote(name);
}
