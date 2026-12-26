using System.Data;
using System.Data.SqlTypes;
using System.Diagnostics;
using System.Globalization;
using System.Security.Authentication;
using System.Text;
using Docent.Core;
using Microsoft.Data.SqlClient;

namespace Docent.SqlServer;

/// <summary>Runs gate-approved SQL. It does not check the SQL itself.</summary>
public sealed class SqlServerQueryRunner(string connectionString) : IQueryRunner
{
    // How long a stopped query gets to acknowledge before the runner stops waiting for it.
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(3);

    public async Task<QueryResult> RunAsync(string sql, Policy policy, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        // One deadline for connect, execute and every row. CommandTimeout restarts on each read, so it cannot do this.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(policy.TimeoutMs);
        // The driver does not hold to either limit on a link that has gone silent: it waits for the server to
        // confirm the cancel, and its transaction calls block. So the wait itself has a deadline of its own.
        using var giveUp = new CancellationTokenSource(TimeSpan.FromMilliseconds(policy.TimeoutMs) + Grace);
        using var onCancel = ct.Register(() => giveUp.CancelAfter(Grace));
        try
        {
            var token = deadline.Token;
            var work = Task.Run(() => ExecuteAsync(sql, policy, clock, token), CancellationToken.None);
            try
            {
                return await work.WaitAsync(giveUp.Token);
            }
            catch (OperationCanceledException) when (!work.IsCompleted)
            {
                // Left to finish by itself. Its siblings in the pool sit on the same dead link.
                _ = work.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                ForgetPool();
                ct.ThrowIfCancellationRequested();
                throw TimedOut(policy);
            }
        }
        catch (QueryFailedException)
        {
            throw;
        }
        catch (Exception e)
        {
            // Nothing from the original exception may pass: server messages echo data values.
            ct.ThrowIfCancellationRequested();
            if (deadline.IsCancellationRequested) throw TimedOut(policy);
            throw new QueryFailedException(Describe(e, policy));
        }
    }

    private async Task<QueryResult> ExecuteAsync(string sql, Policy policy, Stopwatch clock, CancellationToken ct)
    {
        await using var connection = Connections.Create(connectionString);
        try
        {
            await connection.OpenAsync(ct);
            return await QueryAsync(connection, sql, policy, clock, ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested && IsLost(connection, e))
        {
            SqlConnection.ClearPool(connection);
            throw new QueryFailedException(Unreachable(e));
        }
    }

    private static async Task<QueryResult> QueryAsync(
        SqlConnection connection, string sql, Policy policy, Stopwatch clock, CancellationToken ct)
    {
        await using (var setup = new SqlCommand(string.Create(CultureInfo.InvariantCulture,
            $"SET LOCK_TIMEOUT {Math.Max(0, policy.LockTimeoutMs)}; SET DEADLOCK_PRIORITY LOW; SET IMPLICIT_TRANSACTIONS OFF; SET QUERY_GOVERNOR_COST_LIMIT {Math.Max(0, policy.QueryCostLimit)};"),
            connection))
        {
            await setup.ExecuteNonQueryAsync(ct);
        }

        var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        try
        {
            await using var command = new SqlCommand(sql, connection, transaction)
            {
                CommandTimeout = policy.TimeoutMs / 1000 + 2, // backstop only
            };
            // Sends an attention, which stops the query on the server, not just the wait for it.
            using var cancel = ct.Register(command.Cancel);
            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);

            var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList();
            var rows = new List<IReadOnlyList<object?>>();
            long charsLeft;
            try { charsLeft = ResultBudget.AfterColumns(policy, columns); }
            catch (QueryFailedException)
            {
                // Closing the reader would otherwise pull every row across the network.
                command.Cancel();
                throw;
            }
            var budget = new MaskedBudget(policy);
            var truncated = false;

            while (await reader.ReadAsync(ct))
            {
                // A row that does not fit is dropped whole: a cut value could slip past the masker.
                if (rows.Count >= policy.MaxRows || ReadRow(reader, ref charsLeft, budget) is not { } row)
                {
                    truncated = true;
                    break;
                }
                rows.Add(row);
            }

            ct.ThrowIfCancellationRequested();
            // Without this, closing the reader would pull every remaining row across the network.
            if (truncated) command.Cancel();

            return new QueryResult(columns, rows, truncated, clock.ElapsedMilliseconds);
        }
        finally
        {
            try
            {
                await transaction.RollbackAsync(CancellationToken.None);
            }
            catch (Exception e) when (e is SqlException or InvalidOperationException)
            {
                // The server already ended it or the connection broke. Do not reuse the connection.
                SqlConnection.ClearPool(connection);
            }
            await transaction.DisposeAsync();
        }
    }

    private void ForgetPool()
    {
        using var connection = Connections.Create(connectionString);
        SqlConnection.ClearPool(connection);
    }

    // Severity 20 and up ends the connection, as KILL and transport errors do.
    private static bool IsLost(SqlConnection connection, Exception e) =>
        e is not QueryFailedException && (connection.State != ConnectionState.Open || e is SqlException { Class: >= 20 });

    private static string Unreachable(Exception e)
    {
        var number = e is SqlException sql ? $" (SQL Server error {sql.Number})" : "";
        return CertificateHint(e) is { } hint
            ? hint + number
            : "The database could not be reached, or the connection was lost. Try again; if it keeps failing, "
              + "the operator should check the server and the network." + number;
    }

    /// <summary>Null unless the server's certificate was refused.</summary>
    internal static string? CertificateHint(Exception e)
    {
        // Untrusted issuer, wrong name, expired: Windows codes, which the driver uses on Linux too for the first.
        var refused = e is SqlException { Number: -2146893019 or -2146893022 or -2146893016 };
        for (var inner = e.InnerException; inner is not null && !refused; inner = inner.InnerException)
            refused = inner is AuthenticationException;
        return refused
            ? "The database server's certificate was not accepted. The operator should install a certificate this "
              + "machine trusts. Adding TrustServerCertificate=True to the connection string skips the check, but "
              + "then anyone on the network path can impersonate the server and read the traffic."
            : null;
    }

    /// <summary>Null when the row does not fit in the character budget.</summary>
    private static object?[]? ReadRow(SqlDataReader reader, ref long charsLeft, MaskedBudget masked)
    {
        var row = new object?[reader.FieldCount];
        var left = charsLeft;
        for (var i = 0; i < row.Length; i++)
        {
            var type = reader.GetDataTypeName(i);
            if (type.EndsWith("hierarchyid", StringComparison.OrdinalIgnoreCase)
                || type.EndsWith("geometry", StringComparison.OrdinalIgnoreCase)
                || type.EndsWith("geography", StringComparison.OrdinalIgnoreCase))
                throw new QueryFailedException("A column has a type that cannot be returned. CAST it to text or leave it out.");

            if (reader.IsDBNull(i))
            {
                left -= masked.Fixed(i) ? MaskedBudget.Cost : ResultBudget.Least;
                if (left < 0) return null;
                continue;
            }

            var fieldType = reader.GetFieldType(i);
            var most = masked.Fixed(i) ? masked.RawLeft : left;
            long size;
            if (fieldType == typeof(string))
            {
                var text = ReadText(reader, i, most);
                if (text is null) return null;
                row[i] = text;
                size = text.Length;
            }
            else if (fieldType == typeof(byte[]))
            {
                var bytes = ReadBytes(reader, i, most / 2);
                if (bytes is null) return null;
                row[i] = bytes;
                size = bytes.Length * 2L;
            }
            else
            {
                // GetSqlDecimal throws on money, which also arrives as decimal and always fits one.
                row[i] = fieldType == typeof(decimal) && !type.EndsWith("money", StringComparison.OrdinalIgnoreCase)
                    ? ReadDecimal(reader.GetSqlDecimal(i))
                    : reader.GetValue(i);
                size = Convert.ToString(row[i], CultureInfo.InvariantCulture)?.Length ?? 0;
            }

            if (masked.Fixed(i))
            {
                masked.RawLeft -= size;
                if (masked.RawLeft < 0) return null;
                size = MaskedBudget.Cost;
            }
            left -= ResultBudget.Charge(size);
            if (left < 0) return null;
        }

        charsLeft = left;
        return row;
    }

    // SQL Server decimals hold 38 digits, .NET decimals about 28.
    private static object ReadDecimal(SqlDecimal value)
    {
        try { return value.Value; }
        catch (OverflowException) { return value.ToString(); }
    }

    // Read in chunks so a huge value is never loaded whole just to be thrown away.
    private static string? ReadText(SqlDataReader reader, int ordinal, long limit)
    {
        var text = new StringBuilder();
        var buffer = new char[4096];
        long read;
        while ((read = reader.GetChars(ordinal, text.Length, buffer, 0, buffer.Length)) > 0)
        {
            text.Append(buffer, 0, (int)read);
            if (text.Length > limit) return null;
        }
        return text.ToString();
    }

    private static byte[]? ReadBytes(SqlDataReader reader, int ordinal, long limit)
    {
        using var bytes = new MemoryStream();
        var buffer = new byte[4096];
        long read;
        while ((read = reader.GetBytes(ordinal, bytes.Length, buffer, 0, buffer.Length)) > 0)
        {
            bytes.Write(buffer, 0, (int)read);
            if (bytes.Length > limit) return null;
        }
        return bytes.ToArray();
    }

    private static QueryFailedException TimedOut(Policy policy) =>
        new($"The query took longer than {policy.TimeoutMs} ms and was stopped. Filter or aggregate more.");

    private static string Describe(Exception e, Policy policy)
    {
        if (e is not SqlException sql) return "The query could not be run.";

        var reason = sql.Number switch
        {
            -2 => TimedOut(policy).Message,
            102 or 156 or 319 => "SQL syntax error.",
            207 => "A column name in the query does not exist.",
            208 => "A table or view in the query does not exist.",
            209 => "A column name is ambiguous. Qualify it with its table.",
            229 or 262 or 916 => "The database login is not allowed to read something in this query.",
            230 => "The database login is not allowed to read a column this query needs. SQL Server also refuses "
                + "COUNT(*), COUNT(1) and EXISTS (SELECT * ...) when the query names no column of a table that has a "
                + "denied one: count a named column instead, such as COUNT(t.<key column>), or select one in EXISTS.",
            241 or 242 or 245 or 248 or 8114 or 8169 or 9803 =>
                "A value could not be converted to the requested type. Use TRY_CAST or TRY_CONVERT.",
            220 or 232 or 517 or 8115 => "A calculation or conversion overflowed.",
            8134 => "Division by zero. Use NULLIF on the divisor.",
            8120 or 8127 => "A selected column must be grouped or aggregated.",
            8649 => "The query was not run: its estimated cost is above the limit. Filter to a narrower range "
                + "or aggregate more, and check that every join has a join condition.",
            1205 => "The query was stopped because of a deadlock. It can be tried again.",
            1222 => "A table is locked by another user and the wait limit was reached. Try again later.",
            _ => "The database rejected the query.",
        };
        return $"{reason} (SQL Server error {sql.Number})";
    }
}
