using Microsoft.Data.SqlClient;

namespace Docent.SqlServer;

internal static class Connections
{
    public static SqlConnection Create(string connectionString) =>
        new(new SqlConnectionStringBuilder(connectionString)
        {
            ApplicationName = "Docent",
            MultipleActiveResultSets = false,
            PersistSecurityInfo = false,
            Enlist = false,
        }.ConnectionString);

    public static async Task<List<T>> ReadAsync<T>(
        this SqlConnection connection, string sql, Func<SqlDataReader, T> map, CancellationToken ct)
    {
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
        await using var reader = await command.ExecuteReaderAsync(ct);
        var rows = new List<T>();
        while (await reader.ReadAsync(ct)) rows.Add(map(reader));
        return rows;
    }
}
