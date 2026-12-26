using System.Diagnostics;
using Docent.Core;
using MySqlConnector;

namespace Docent.MySql.Tests;

[Collection("mysql")]
public sealed class RunnerTests(ErpDatabase db)
{
    private static readonly Policy Default = new();

    private Task<QueryResult> Run(string sql, Policy? policy = null, string? connection = null) =>
        new MySqlQueryRunner(connection ?? db.ReaderConnection).RunAsync(sql, policy ?? Default, default);

    private async Task<string> Fails(string sql, Policy? policy = null, string? connection = null) =>
        (await Assert.ThrowsAsync<QueryFailedException>(() => Run(sql, policy, connection))).Message;

    // Big enough to outlast any limit set here, on its own.
    private const string Slow = "SELECT COUNT(*) FROM information_schema.COLUMNS a, information_schema.COLUMNS b, "
        + "information_schema.COLUMNS c";

    private string AdminHere => new MySqlConnectionStringBuilder(Live.Admin!) { Database = db.Database }.ConnectionString;

    [LiveFact]
    public async Task Returns_rows_and_column_names()
    {
        var result = await Run("SELECT DOCNO, NETAMT AS amount FROM SALHDR ORDER BY DOCNO");
        Assert.Equal(["DOCNO", "amount"], result.Columns);
        Assert.Equal([10, 900.00m], result.Rows[0]);
        Assert.False(result.Truncated);
    }

    [LiveFact]
    public async Task Stops_at_the_row_limit()
    {
        var result = await Run("SELECT a.TABLE_NAME FROM information_schema.COLUMNS a, information_schema.COLUMNS b",
            Default with { MaxRows = 3 });
        Assert.Equal(3, result.Rows.Count);
        Assert.True(result.Truncated);
    }

    [LiveFact]
    public async Task Drops_whole_rows_past_the_size_limit()
    {
        var result = await Run("SELECT REPEAT('x', 60) AS v FROM SALHDR", Default with { MaxChars = 100 });
        Assert.Single(result.Rows);
        Assert.True(result.Truncated);
    }

    [LiveFact]
    public async Task Null_and_empty_values_and_names_count_and_columns_are_capped()
    {
        const string many = " FROM information_schema.COLUMNS a, information_schema.COLUMNS b";
        var nulls = await Run("SELECT NULL AS a, '' AS b" + many, Default with { MaxRows = 100_000, MaxChars = 1000 });
        Assert.Equal((124, true), (nulls.Rows.Count, nulls.Truncated)); // (1000 - 8) / 8

        var wide = "SELECT " + string.Join(",", Enumerable.Repeat("NULL", 4000)) + many;
        Assert.Contains("at most 500", await Fails(wide));
        var names = "SELECT " + string.Join(",", Enumerable.Range(0, 400).Select(i => $"'' AS x{new string('x', 50)}{i}"));
        Assert.Contains("column names", await Fails(names, Default with { MaxChars = 10_000 }));
    }

    [LiveFact]
    public async Task Stops_a_slow_query()
    {
        var clock = Stopwatch.StartNew();
        Assert.Contains("longer than 500 ms", await Fails(Slow, Default with { TimeoutMs = 500 }));
        Assert.True(clock.ElapsedMilliseconds < 6000);
    }

    [LiveFact]
    public async Task Stops_waiting_for_a_locked_table()
    {
        await using var holder = new MySqlConnection(AdminHere + ";Pooling=false");
        await holder.OpenAsync();
        await new MySqlCommand("LOCK TABLES SALHDR WRITE", holder).ExecuteNonQueryAsync();
        Assert.Contains("locked", await Fails("SELECT DOCNO FROM SALHDR", Default with { LockTimeoutMs = 1000 }));
    }

    // With an administrator's connection, so that the runner alone is what refuses.
    [LiveTheory]
    [InlineData("DELETE FROM SALHDR")]
    [InlineData("UPDATE SALHDR SET REMARK = 'changed'")]
    [InlineData("INSERT SALHDR (DOCNO) VALUES (99)")]
    [InlineData("DROP TABLE SALHDR")]
    [InlineData("CREATE TABLE made (i int)")]
    [InlineData("SELECT 1; DELETE FROM SALHDR")]
    [InlineData("COMMIT; DELETE FROM SALHDR")]
    [InlineData("SELECT 1 -- x\n; DELETE FROM SALHDR")]
    public async Task Refuses_writes_and_second_statements_even_for_an_administrator(string sql)
    {
        await Fails(sql, connection: AdminHere);
        var left = await Run("SELECT COUNT(*) FROM SALHDR WHERE REMARK = 'ok'");
        Assert.Equal(2L, left.Rows[0][0]);
        Assert.NotEqual(0, await db.Error("SELECT i FROM made", AdminHere));
    }

    [LiveFact]
    public async Task Sets_its_own_sql_mode_and_a_read_only_session()
    {
        var result = await Run("SELECT @@session.sql_mode, @@session.transaction_read_only, \"a\" || 'b'",
            connection: AdminHere);
        Assert.Equal(MySqlQueryRunner.SqlMode, result.Rows[0][0]);
        Assert.Equal(1L, Convert.ToInt64(result.Rows[0][1]));
        Assert.Equal(0L, Convert.ToInt64(result.Rows[0][2])); // || is OR, not concatenation
    }

    [LiveFact]
    public async Task A_named_lock_does_not_outlive_the_query()
    {
        await Run("SELECT GET_LOCK('docent_test', 0)");
        var free = await Run("SELECT IS_FREE_LOCK('docent_test')");
        Assert.Equal(1L, Convert.ToInt64(free.Rows[0][0]));
    }

    [LiveFact]
    public async Task Errors_name_the_problem_and_no_data()
    {
        Assert.Contains("not allowed", await Fails("SELECT PANNO FROM EMPMST01"));
        var message = await Fails("SELECT EXTRACTVALUE('<a/>', PANNO) FROM EMPMST01", connection: AdminHere);
        Assert.DoesNotContain("CANARY", message);
        Assert.Contains("column name", await Fails("SELECT nothing FROM SALHDR"));
    }

    [LiveFact]
    public async Task Values_that_dotnet_cannot_hold_come_back_as_text()
    {
        var result = await Run("SELECT CAST('123456789012345678901234567890123456789' AS DECIMAL(65,0)), "
            + "CAST('00000000-0000-0000-0000-000000000000' AS CHAR(36)), CAST(NULL AS DATE), DATE '2026-01-02'");
        Assert.Equal("123456789012345678901234567890123456789", result.Rows[0][0]);
        Assert.IsType<string>(result.Rows[0][1]);
        Assert.Null(result.Rows[0][2]);
        Assert.Equal(new DateTime(2026, 1, 2), result.Rows[0][3]);
    }

    [LiveFact]
    public async Task A_geometry_value_is_refused() =>
        Assert.Contains("cannot be returned", await Fails("SELECT ST_GeomFromText('POINT(1 1)')"));

    [Fact]
    public async Task No_server_gives_a_message_that_says_nothing_about_the_connection()
    {
        var message = await Fails("SELECT 1",
            connection: "Server=127.0.0.1;Port=1;User ID=someone;Password=hunter2;Database=erp");
        Assert.Contains("could not be reached", message);
        Assert.DoesNotContain("hunter2", message);
    }

    [LiveFact]
    public async Task Cancelling_stops_the_query()
    {
        using var cancel = new CancellationTokenSource(300);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new MySqlQueryRunner(db.ReaderConnection).RunAsync(Slow, Default, cancel.Token));
    }
}
