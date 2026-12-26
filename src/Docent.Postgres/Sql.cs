using Npgsql;

namespace Docent.Postgres;

internal static class Sql
{
    public static string Name(string identifier) => "\"" + Checked(identifier).Replace("\"", "\"\"") + "\"";

    /// <summary>Safe only with standard_conforming_strings on, which every caller sets.</summary>
    public static string Text(string value) => "'" + Checked(value).Replace("'", "''") + "'";

    // The script wraps its blocks in $docent$, so a name holding that would end a block early.
    private static string Checked(string value) =>
        value.Contains('\0') || value.Contains("$docent$", StringComparison.Ordinal)
            ? throw new ArgumentException("A name holds text that cannot be put in a script.")
            : value;

    public static NpgsqlConnectionStringBuilder Settings(string connectionString) => new(connectionString)
    {
        ApplicationName = "Docent",
        // Every use gets a new session, so no setting, lock or cancel request can carry over to the next.
        Pooling = false,
        Enlist = false,
        PersistSecurityInfo = false,
        IncludeErrorDetail = false,
        LogParameters = false,
    };

    public static async Task<List<T>> ReadAsync<T>(
        this NpgsqlConnection connection, string sql, Func<NpgsqlDataReader, T> map, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 120 };
        await using var reader = await command.ExecuteReaderAsync(ct);
        var rows = new List<T>();
        while (await reader.ReadAsync(ct)) rows.Add(map(reader));
        return rows;
    }

    public static async Task ExecuteAsync(this NpgsqlConnection connection, string sql, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 120 };
        await command.ExecuteNonQueryAsync(ct);
    }
}
