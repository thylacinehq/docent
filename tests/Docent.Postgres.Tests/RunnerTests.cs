using System.Diagnostics;
using Docent.Core;
using Npgsql;

namespace Docent.Postgres.Tests;

[Collection("pg")]
public sealed class RunnerTests(Server db)
{
    private static readonly Policy Default = new() { QueryCostLimit = 100_000 };

    private Task<QueryResult> Run(string sql, Policy? policy = null, string? connection = null) =>
        new PostgresQueryRunner(connection ?? db.Reader).RunAsync(sql, policy ?? Default, default);

    private async Task<string> Refused(string sql, Policy? policy = null, string? connection = null) =>
        (await Assert.ThrowsAsync<QueryFailedException>(() => Run(sql, policy, connection))).Message;

    [LiveFact]
    public async Task Values_arrive_as_numbers_bytes_or_the_servers_text()
    {
        var result = await Run("""
            SELECT 1::int2, 2::int4, 3::int8, 4.5::float8, 6.70::numeric(10,2), true, 'a'::text, NULL::int,
                   '\x0102'::bytea, DATE '2026-01-31', ARRAY['x@y.zz', 'b'], '{"k":1}'::jsonb, 'NaN'::float8,
                   123456789012345678901234567890.1::numeric, int4range(1, 3)
            """);
        Assert.Equal(new object?[]
        {
            1, 2, 3L, 4.5, 6.70m, true, "a", null, new byte[] { 1, 2 }, "2026-01-31", "{x@y.zz,b}", "{\"k\": 1}",
            "NaN", "123456789012345678901234567890.1", "[1,3)",
        }, result.Rows[0]);
        Assert.False(result.Truncated);
    }

    [LiveFact]
    public async Task Null_and_empty_values_and_names_count_and_columns_are_capped()
    {
        var nulls = await Run("SELECT NULL::int AS a, '' AS b FROM generate_series(1, 100000)",
            Default with { MaxRows = 100_000, MaxChars = 1000 });
        Assert.Equal((124, true), (nulls.Rows.Count, nulls.Truncated)); // (1000 - 8) / 8

        var wide = "SELECT " + string.Join(",", Enumerable.Repeat("NULL", 1600)) + " FROM generate_series(1, 100000)";
        Assert.Contains("at most 500", await Refused(wide));
        var names = "SELECT " + string.Join(",", Enumerable.Range(0, 400).Select(i => $"'' AS x{new string('x', 50)}{i}"));
        Assert.Contains("column names", await Refused(names, Default with { MaxChars = 10_000 }));
    }

    [LiveFact]
    public async Task A_name_without_a_schema_is_not_found()
    {
        // The search_path is empty, so the server cannot pick a schema the gate did not see.
        Assert.Contains("42P01", await Refused("SELECT empnm FROM empmst01"));

        var result = await Run("SELECT empnm FROM public.empmst01 ORDER BY empno");
        Assert.Equal(["empnm"], result.Columns);
        Assert.Equal(2, result.Rows.Count);
    }

    [LiveFact]
    public async Task Rows_and_text_are_capped()
    {
        var watch = Stopwatch.StartNew();
        var rows = await Run("SELECT g FROM generate_series(1, 50000000) g",
            Default with { MaxRows = 10, QueryCostLimit = 0 });
        Assert.Equal(10, rows.Rows.Count);
        Assert.True(rows.Truncated);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), watch.Elapsed.ToString());

        var text = await Run("SELECT repeat('x', 40) FROM generate_series(1, 10)", Default with { MaxChars = 100 });
        Assert.Equal(2, text.Rows.Count);
        Assert.True(text.Truncated);

        var huge = await Run("SELECT repeat('x', 50000000)", Default with { MaxChars = 100 });
        Assert.Empty(huge.Rows);
        Assert.True(huge.Truncated);
    }

    [LiveFact]
    public async Task A_slow_query_is_stopped_on_the_server()
    {
        var policy = Default with { TimeoutMs = 700, QueryCostLimit = 0 };
        Assert.Contains("longer than 700 ms", await Refused("SELECT pg_sleep(30)", policy));
        await Task.Delay(500);
        Assert.Equal(0L, await db.Scalar(
            $"SELECT count(*) FROM pg_stat_activity WHERE usename = '{db.Login}' AND state <> 'idle'"));
    }

    [LiveFact]
    public async Task A_lock_is_not_waited_for_past_the_limit()
    {
        await using var holder = new NpgsqlConnection(db.AdminConnection);
        await holder.OpenAsync();
        await using var transaction = await holder.BeginTransactionAsync();
        await using var take = new NpgsqlCommand("LOCK TABLE public.salhdr IN ACCESS EXCLUSIVE MODE", holder);
        await take.ExecuteNonQueryAsync();

        var message = await Refused("SELECT docno FROM public.salhdr", Default with { LockTimeoutMs = 200 });
        Assert.Contains("locked by another user", message);
    }

    [LiveFact]
    public async Task A_dear_query_is_not_started()
    {
        var watch = Stopwatch.StartNew();
        Assert.Contains("estimated cost", await Refused(
            "SELECT count(*) FROM generate_series(1, 100000) a, generate_series(1, 100000) b",
            Default with { QueryCostLimit = 1000 }));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5));
    }

    // As the superuser, so only the runner stands in the way.
    [LiveTheory]
    [InlineData("SELECT 1; DELETE FROM public.salhdr", "42601")]
    [InlineData("SELECT 1; COMMIT; DELETE FROM public.salhdr", "42601")]
    [InlineData("COMMIT; DELETE FROM public.salhdr", "42601")]
    [InlineData("DELETE FROM public.salhdr", "25006")]
    [InlineData("WITH d AS (DELETE FROM public.salhdr RETURNING *) SELECT * FROM d", "25006")]
    [InlineData("SELECT set_config('transaction_read_only', 'off', true)", "25001")]
    public async Task Nothing_is_written_even_with_a_superuser_and_no_gate(string sql, string state)
    {
        foreach (var cost in new[] { 0, 100_000 })
            Assert.Contains(state, await Refused(sql, Default with { QueryCostLimit = cost }, db.AdminConnection));
        Assert.Equal(2L, await db.Scalar("SELECT count(*) FROM public.salhdr"));
    }

    // PostgreSQL allows this in a read-only transaction, so it is the rollback that undoes it here, and the
    // revoked EXECUTE that stops the real login.
    [LiveFact]
    public async Task A_large_object_write_is_undone_and_refused_to_the_login()
    {
        // Newer versions refuse it outright; older ones run it.
        try { await Run("SELECT lo_create(0)", connection: db.AdminConnection); }
        catch (QueryFailedException e) { Assert.Contains("25006", e.Message); }
        Assert.Equal(0L, await db.Scalar("SELECT count(*) FROM pg_largeobject_metadata"));
        Assert.Contains("42501", await Refused("SELECT lo_create(0)"));
    }

    [LiveFact]
    public async Task Session_state_does_not_outlive_the_query()
    {
        await Run("SELECT pg_advisory_lock(42), set_config('statement_timeout', '0', false)");
        await Task.Delay(200);
        Assert.Equal(0L, await db.Scalar("SELECT count(*) FROM pg_locks WHERE locktype = 'advisory'"));
    }

    [LiveFact]
    public async Task Errors_do_not_echo_data()
    {
        var message = await Refused("SELECT empnm::int FROM public.empmst01");
        Assert.DoesNotContain("Test Person", message);
        Assert.Contains("22P02", message);
        Assert.Contains("42703", await Refused("SELECT nosuch FROM public.empmst01"));
        Assert.Contains("42P01", await Refused("SELECT 1 FROM public.nosuch"));
    }

    [LiveFact]
    public async Task A_cancelled_call_throws_cancellation()
    {
        using var cancel = new CancellationTokenSource(300);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new PostgresQueryRunner(db.Reader)
            .RunAsync("SELECT pg_sleep(30)", Default with { QueryCostLimit = 0 }, cancel.Token));
    }

    [LiveFact]
    public async Task An_unreachable_server_or_wrong_password_says_nothing_about_it()
    {
        var bad = new NpgsqlConnectionStringBuilder(db.Reader) { Password = "Secret_Wrong_1!" }.ConnectionString;
        var message = await Refused("SELECT 1", connection: bad);
        Assert.DoesNotContain(db.Login, message);
        var nowhere = new NpgsqlConnectionStringBuilder(db.Reader) { Port = 1 }.ConnectionString;
        Assert.Contains("could not be reached", await Refused("SELECT 1", connection: nowhere));
    }
}
