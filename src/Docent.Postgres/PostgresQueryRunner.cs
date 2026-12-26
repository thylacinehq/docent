using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using Docent.Core;
using Npgsql;

namespace Docent.Postgres;

/// <summary>Runs gate-approved SQL. It does not check the SQL itself.</summary>
public sealed class PostgresQueryRunner(string connectionString) : IQueryRunner
{
    // How long a stopped query gets to acknowledge before the runner stops waiting for it.
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(3);

    public async Task<QueryResult> RunAsync(string sql, Policy policy, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(policy.TimeoutMs);
        // A silent link can block the driver past its own limits, so the wait has a deadline of its own.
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
        await using var connection = new NpgsqlConnection(Sql.Settings(connectionString).ConnectionString);
        await connection.OpenAsync(ct);
        var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        try
        {
            // search_path is empty: the gate requires a schema on every table, and a bare function, operator or
            // type can then only come from pg_catalog, never from something a database user created.
            // 0 would mean "no limit" for both timeouts, hence at least 1.
            await connection.ExecuteAsync(string.Create(CultureInfo.InvariantCulture, $"""
                SET TRANSACTION READ ONLY;
                SET LOCAL statement_timeout = {Math.Max(1, policy.TimeoutMs)};
                SET LOCAL lock_timeout = {Math.Max(1, policy.LockTimeoutMs)};
                SET LOCAL idle_in_transaction_session_timeout = {Math.Max(1, policy.TimeoutMs)};
                SET LOCAL search_path = '';
                SET LOCAL standard_conforming_strings = on;
                SET LOCAL DateStyle = 'ISO, YMD';
                SET LOCAL bytea_output = 'hex';
                """), ct);

            // An index scan returns rows in the order of the index keys, which can rank hidden values.
            if (!policy.AllowIndexOrderLeak
                && policy.DenyColumns.Count + policy.MaskColumns.Count + policy.TextColumns.Count > 0)
                await connection.ExecuteAsync("SET LOCAL enable_indexscan = off; SET LOCAL enable_indexonlyscan = off", ct);

            if (policy.QueryCostLimit > 0) await CheckCostAsync(connection, sql, policy.QueryCostLimit, ct);

            await using var command = Single(sql, connection, policy);
            // Every value arrives as the server's own text, so no type reaches the masker as something it
            // does not scan (arrays, JSON, ranges, composites).
            command.AllResultTypesAreUnknown = true;
            var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);
            var truncated = false;
            try
            {
                var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList();
                var rows = new List<IReadOnlyList<object?>>();
                long charsLeft;
                try { charsLeft = ResultBudget.AfterColumns(policy, columns); }
                catch (QueryFailedException)
                {
                    // Closing the reader would otherwise pull every row across the network.
                    truncated = true;
                    command.Cancel();
                    throw;
                }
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
                // Without this, closing the reader would pull every remaining row across the network.
                if (truncated) command.Cancel();
                return new QueryResult(columns, rows, truncated, clock.ElapsedMilliseconds);
            }
            finally
            {
                try { await reader.DisposeAsync(); }
                catch (NpgsqlException) when (truncated) { } // the cancel arriving
            }
        }
        finally
        {
            // The connection is not pooled: if this fails, closing it ends the transaction on the server.
            try
            {
                await transaction.RollbackAsync(CancellationToken.None);
                await transaction.DisposeAsync();
            }
            catch (Exception e) when (e is NpgsqlException or InvalidOperationException) { }
        }
    }

    // Npgsql splits text at semicolons into several statements unless the command has a positional
    // parameter. With this unused one the text goes to the server as it is, and the server refuses a
    // second statement.
    private static NpgsqlCommand Single(string sql, NpgsqlConnection connection, Policy policy)
    {
        var command = new NpgsqlCommand(sql, connection) { CommandTimeout = policy.TimeoutMs / 1000 + 2 };
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = 0 });
        return command;
    }

    private static async Task CheckCostAsync(NpgsqlConnection connection, string sql, int limit, CancellationToken ct)
    {
        await using var command = Single("EXPLAIN (FORMAT JSON) " + sql, connection, new Policy());
        command.AllResultTypesAreUnknown = true;
        var plan = (string)(await command.ExecuteScalarAsync(ct))!;
        using var json = JsonDocument.Parse(plan);
        var cost = json.RootElement[0].GetProperty("Plan").GetProperty("Total Cost").GetDouble();
        if (!(cost <= limit))
            throw new QueryFailedException("The query was not run: its estimated cost is above the limit. Filter "
                + "to a narrower range or aggregate more, and check that every join has a join condition.");
    }

    /// <summary>Null when the row does not fit in the character budget.</summary>
    private static object?[]? ReadRow(NpgsqlDataReader reader, ref long charsLeft, MaskedBudget masked)
    {
        var row = new object?[reader.FieldCount];
        var left = charsLeft;
        for (var i = 0; i < row.Length; i++)
        {
            if (reader.IsDBNull(i))
            {
                left -= masked.Fixed(i) ? MaskedBudget.Cost : ResultBudget.Least;
                if (left < 0) return null;
                continue;
            }
            var type = reader.GetDataTypeOID(i);
            var text = ReadText(reader, i, masked.Fixed(i) ? masked.RawLeft : left);
            if (text is null) return null;
            if (masked.Fixed(i))
            {
                masked.RawLeft -= text.Length;
                left -= MaskedBudget.Cost;
            }
            else left -= ResultBudget.Charge(text.Length);
            if (left < 0) return null;
            row[i] = Value(type, text);
        }

        charsLeft = left;
        return row;
    }

    // Built-in type OIDs. Anything not listed stays text.
    private static object Value(uint type, string text)
    {
        var invariant = CultureInfo.InvariantCulture;
        return type switch
        {
            16 => text == "t",
            21 or 23 => int.Parse(text, invariant),
            20 => long.Parse(text, invariant),
            700 or 701 when double.TryParse(text, NumberStyles.Float, invariant, out var d) && double.IsFinite(d) => d,
            // numeric can hold more digits than decimal, and NaN; those stay text.
            1700 when text.Length <= 28 && decimal.TryParse(text, NumberStyles.Number, invariant, out var m) => m,
            17 when text.StartsWith("\\x", StringComparison.Ordinal) => Convert.FromHexString(text.AsSpan(2)),
            _ => text,
        };
    }

    // Read in chunks so a huge value is never loaded whole just to be thrown away.
    private static string? ReadText(NpgsqlDataReader reader, int ordinal, long limit)
    {
        using var source = reader.GetTextReader(ordinal);
        var text = new StringBuilder();
        var buffer = new char[4096];
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            text.Append(buffer, 0, read);
            if (text.Length > limit) return null;
        }
        return text.ToString();
    }

    private static QueryFailedException TimedOut(Policy policy) =>
        new($"The query took longer than {policy.TimeoutMs} ms and was stopped. Filter or aggregate more.");

    /// <summary>Null unless the server's certificate was refused.</summary>
    internal static string? CertificateHint(Exception e)
    {
        for (var inner = e; inner is not null; inner = inner.InnerException)
            if (inner is AuthenticationException)
                return "The database server's certificate was not accepted. The operator should install a "
                    + "certificate this machine trusts.";
        return null;
    }

    private static string Describe(Exception e, Policy policy)
    {
        if (CertificateHint(e) is { } hint) return hint;
        if (e is not PostgresException error)
            return e is NpgsqlException or IOException or TimeoutException
                ? "The database could not be reached, or the connection was lost. Try again; if it keeps failing, "
                  + "the operator should check the server and the network."
                : "The query could not be run.";

        var reason = error.SqlState switch
        {
            "57014" => TimedOut(policy).Message,
            "42601" => "SQL syntax error.",
            "42703" => "A column name in the query does not exist.",
            "42P01" => "A table or view in the query does not exist.",
            "42702" or "42P09" => "A column name is ambiguous. Qualify it with its table.",
            "42501" => "The database login is not allowed to read something in this query. SELECT * fails on a table "
                + "that has a denied column: name the columns.",
            "42883" => "A function or operator in the query does not exist for these argument types. Cast the values.",
            "42804" or "42846" or "22007" or "22008" or "22P02" or "22023" =>
                "A value could not be converted to the requested type.",
            "22003" => "A calculation or conversion overflowed.",
            "22012" => "Division by zero. Use NULLIF on the divisor.",
            "42803" => "A selected column must be grouped or aggregated.",
            "40P01" or "40001" => "The query was stopped by a conflict with another session. It can be tried again.",
            "55P03" => "A table is locked by another user and the wait limit was reached. Try again later.",
            "25006" => "The query tried to change data. Docent only reads.",
            "28000" or "28P01" or "3D000" or "53300" or "57P01" or "57P02" or "57P03" =>
                "The database could not be reached, or refused the login. The operator should check the server.",
            _ => "The database rejected the query.",
        };
        return $"{reason} (PostgreSQL error {error.SqlState})";
    }
}
