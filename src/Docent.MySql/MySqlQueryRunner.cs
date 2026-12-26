using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Security.Authentication;
using Docent.Core;
using MySqlConnector;

namespace Docent.MySql;

/// <summary>
/// A value of a masked column that has no .NET form (a partly zero date, a very long decimal). It is not a
/// string, so the masker hides all of it instead of showing its last characters.
/// </summary>
public sealed record UnshownValue(string Text)
{
    public override string ToString() => Text;
}

/// <summary>
/// Runs gate-approved SQL. It does not check the SQL itself. MySQL has no estimated-cost governor, so
/// <see cref="Policy.QueryCostLimit"/> is not applied; the time limit is.
/// </summary>
public sealed class MySqlQueryRunner(string connectionString) : IQueryRunner
{
    /// <summary>
    /// Set on every connection, so that quotes, backslashes and || mean what the gate's parser takes them
    /// to mean, whatever the server's own sql_mode is. This is the MySQL 8 default.
    /// </summary>
    public const string SqlMode = "ONLY_FULL_GROUP_BY,STRICT_TRANS_TABLES,NO_ZERO_IN_DATE,NO_ZERO_DATE,"
        + "ERROR_FOR_DIVISION_BY_ZERO,NO_ENGINE_SUBSTITUTION";

    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(3);

    public async Task<QueryResult> RunAsync(string sql, Policy policy, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        // One deadline for connect, execute and every row.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(policy.TimeoutMs);
        // A link that has gone silent can leave the driver waiting, so the wait has a deadline of its own.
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
                _ = work.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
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
        await connection.OpenAsync(ct);

        var lockSeconds = Math.Max(1, (Math.Max(0, policy.LockTimeoutMs) + 999) / 1000);
        await connection.ExecuteAsync(string.Create(CultureInfo.InvariantCulture,
            $"SET SESSION sql_mode = '{SqlMode}', max_execution_time = {Math.Max(1, policy.TimeoutMs)}, "
            + $"lock_wait_timeout = {lockSeconds}, innodb_lock_wait_timeout = {lockSeconds}; "
            + $"SET SESSION TRANSACTION READ ONLY"), ct);

        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, true, ct);
        try
        {
            // The driver runs "a; b" as two statements. The server's own PREPARE takes exactly one, so the
            // SQL goes to the server as a value and is prepared there.
            await using (var hold = new MySqlCommand("SET @docent_sql = @text", connection, transaction))
            {
                hold.Parameters.AddWithValue("@text", sql);
                await hold.ExecuteNonQueryAsync(ct);
            }
            await using (var prepare = new MySqlCommand("PREPARE docent_query FROM @docent_sql", connection, transaction))
                await prepare.ExecuteNonQueryAsync(ct);

            await using var command = new MySqlCommand("EXECUTE docent_query", connection, transaction)
            {
                CommandTimeout = policy.TimeoutMs / 1000 + 2, // backstop only
            };
            await using var reader = await command.ExecuteReaderAsync(ct);

            var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList();
            var rows = new List<IReadOnlyList<object?>>();
            long charsLeft;
            try { charsLeft = ResultBudget.AfterColumns(policy, columns); }
            catch (QueryFailedException)
            {
                // Closing the reader would otherwise pull every row across the network.
                command.Cancel();
                try { await reader.DisposeAsync(); }
                catch (MySqlException e) when (e.ErrorCode == MySqlErrorCode.QueryInterrupted) { }
                throw;
            }
            var truncated = false;
            var budget = new MaskedBudget(policy);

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
            var result = new QueryResult(columns, rows, truncated, clock.ElapsedMilliseconds);
            if (truncated)
            {
                // Without this, closing the reader would pull every remaining row across the network.
                command.Cancel();
                try
                {
                    await reader.DisposeAsync();
                }
                catch (MySqlException e) when (e.ErrorCode == MySqlErrorCode.QueryInterrupted) { }
            }
            return result;
        }
        finally
        {
            try
            {
                await transaction.RollbackAsync(CancellationToken.None);
            }
            catch (Exception e) when (e is MySqlException or InvalidOperationException)
            {
                // The server already ended it or the connection broke. The connection is never reused.
            }
        }
    }

    /// <summary>Null when the row does not fit in the character budget.</summary>
    private static object?[]? ReadRow(MySqlDataReader reader, ref long charsLeft, MaskedBudget masked)
    {
        var row = new object?[reader.FieldCount];
        var left = charsLeft;
        for (var i = 0; i < row.Length; i++)
        {
            var type = reader.GetDataTypeName(i);
            if (type.Contains("GEOMETRY", StringComparison.OrdinalIgnoreCase))
                throw new QueryFailedException("A column has a type that cannot be returned. Use ST_AsText or leave it out.");
            if (reader.IsDBNull(i))
            {
                left -= masked.Fixed(i) ? MaskedBudget.Cost : ResultBudget.Least;
                if (left < 0) return null;
                continue;
            }

            var value = type.Contains("DECIMAL", StringComparison.OrdinalIgnoreCase) ? ReadDecimal(reader, i) : reader.GetValue(i);
            // Zero and partly zero dates have no .NET value.
            if (value is MySqlDateTime date)
                value = date.IsValidDateTime ? date.GetDateTime() : string.Create(CultureInfo.InvariantCulture,
                    $"{date.Year:0000}-{date.Month:00}-{date.Day:00}");
            var size = value switch
            {
                string text => text.Length,
                byte[] bytes => bytes.Length * 2L,
                _ => Convert.ToString(value, CultureInfo.InvariantCulture)?.Length ?? 0,
            };
            if (masked.Fixed(i))
            {
                masked.RawLeft -= size;
                if (masked.RawLeft < 0) return null;
                size = MaskedBudget.Cost;
                // A number or date that had to be written as text.
                if (value is string converted && (type.Contains("DECIMAL", StringComparison.OrdinalIgnoreCase)
                        || type.Contains("DATE", StringComparison.OrdinalIgnoreCase)
                        || type.Contains("TIME", StringComparison.OrdinalIgnoreCase)))
                    value = new UnshownValue(converted);
            }
            row[i] = value;
            left -= masked.Fixed(i) ? size : ResultBudget.Charge(size);
            if (left < 0) return null;
        }

        charsLeft = left;
        return row;
    }

    // MySQL decimals hold 65 digits, .NET decimals about 28.
    private static object ReadDecimal(MySqlDataReader reader, int ordinal)
    {
        try { return reader.GetDecimal(ordinal); }
        catch (Exception e) when (e is OverflowException or FormatException) { return reader.GetMySqlDecimal(ordinal).ToString(); }
    }

    private static QueryFailedException TimedOut(Policy policy) =>
        new($"The query took longer than {policy.TimeoutMs} ms and was stopped. Filter or aggregate more.");

    private static string Describe(Exception e, Policy policy)
    {
        for (var inner = e; inner is not null; inner = inner.InnerException)
            if (inner is AuthenticationException)
                return "The database server's certificate was not accepted. The operator should install a certificate "
                    + "this machine trusts.";
        if (e is not MySqlException sql) return "The query could not be run.";

        var reason = sql.Number switch
        {
            1317 or 3024 => TimedOut(policy).Message,
            1064 => "SQL syntax error, or more than one statement.",
            1054 => "A column name in the query does not exist.",
            1049 or 1146 => "A table or view in the query does not exist.",
            1052 => "A column name is ambiguous. Qualify it with its table.",
            1044 or 1142 or 1143 or 1227 or 1356 or 1370 or 1449 =>
                "The database login is not allowed to read something in this query. A column may be denied: "
                + "name the columns you need instead of using *.",
            1292 or 1366 or 1411 => "A value could not be converted to the requested type.",
            1264 or 1690 => "A calculation or conversion overflowed.",
            1365 => "Division by zero. Use NULLIF on the divisor.",
            1055 or 1140 => "A selected column must be grouped or aggregated.",
            1213 => "The query was stopped because of a deadlock. It can be tried again.",
            1205 or 3572 => "A table is locked by another user and the wait limit was reached. Try again later.",
            1792 => "Only read queries are allowed.",
            1042 or 1043 or 2006 or 2013 => "The database could not be reached, or the connection was lost. Try again; "
                + "if it keeps failing, the operator should check the server and the network.",
            _ => "The database rejected the query.",
        };
        return $"{reason} (MySQL error {sql.Number})";
    }
}
