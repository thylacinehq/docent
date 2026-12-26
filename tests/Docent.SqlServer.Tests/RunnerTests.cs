using System.Diagnostics;
using Docent.Core;
using Microsoft.Data.SqlClient;

namespace Docent.SqlServer.Tests;

[Collection("sql")]
public sealed class RunnerTests(ErpDatabase db)
{
    private static readonly Policy Default = new();

    private Task<QueryResult> Run(string sql, Policy? policy = null) =>
        new SqlServerQueryRunner(db.ReaderConnection).RunAsync(sql, policy ?? Default, default);

    private async Task<string> Failure(string sql, Policy? policy = null) =>
        (await Assert.ThrowsAsync<QueryFailedException>(() => Run(sql, policy))).Message;

    [LiveFact]
    public async Task Returns_columns_rows_and_nulls()
    {
        var result = await Run("SELECT EMPNO, EMPNM, CAST(NULL AS int) AS N FROM dbo.EMPMST01 ORDER BY EMPNO");
        Assert.Equal(["EMPNO", "EMPNM", "N"], result.Columns);
        Assert.Equal([1, "Test Person One", null], result.Rows[0]);
        Assert.False(result.Truncated);
    }

    [LiveFact]
    public async Task A_query_estimated_above_the_cost_limit_is_not_started()
    {
        const string dear = "SELECT TOP 1 a.name FROM sys.all_columns a CROSS JOIN sys.all_columns b "
                            + "CROSS JOIN sys.all_columns c ORDER BY a.name + b.name + c.name";
        var message = await Failure(dear);
        Assert.Contains("Filter to a narrower range or aggregate more", message);
        Assert.Contains("8649", message);
        // 0 turns the check off, so the same query starts and runs until the time limit.
        Assert.Contains("took longer", await Failure(dear, Default with { QueryCostLimit = 0, TimeoutMs = 1500 }));
        // The setting does not stay on the pooled connection.
        Assert.Single((await Run("SELECT 1 AS A", Default with { QueryCostLimit = 1 })).Rows);
    }

    [LiveFact]
    public async Task Returns_awkward_types()
    {
        var long_ = new string('x', 9000);
        var result = await Run("""
            SELECT CAST('<a>1</a>' AS xml), CAST(0x0102 AS varbinary(max)), CAST(N'v' AS sql_variant),
                   CAST('12345678901234567890123456789012345.67' AS decimal(38,2)),
                   REPLICATE(CAST(N'x' AS nvarchar(max)), 9000), CAST('2026-01-02' AS date),
                   CAST(N'old' AS ntext), CAST(1 AS bit)
            """);
        var row = result.Rows[0];
        Assert.Equal("<a>1</a>", row[0]);
        Assert.Equal(new byte[] { 1, 2 }, (byte[])row[1]!);
        Assert.Equal("v", row[2]);
        Assert.Equal("12345678901234567890123456789012345.67", row[3]);
        Assert.Equal(long_, row[4]);
        Assert.Equal(new DateTime(2026, 1, 2), row[5]);
        Assert.Equal("old", row[6]);
        Assert.Equal(true, row[7]);
        Assert.Contains("CAST it to text", await Failure("SELECT CAST('/1/' AS hierarchyid)"));
    }

    [LiveFact]
    public async Task Null_and_empty_values_and_names_count_and_columns_are_capped()
    {
        var nulls = await Run("SELECT CAST(NULL AS int) AS a, '' AS b FROM sys.all_columns",
            Default with { MaxRows = 100_000, MaxChars = 1000 });
        Assert.Equal((124, true), (nulls.Rows.Count, nulls.Truncated)); // (1000 - 8) / 8

        var wide = "SELECT " + string.Join(",", Enumerable.Repeat("NULL", 4096)) + " FROM sys.all_columns";
        Assert.Contains("at most 500", await Failure(wide));
        var names = "SELECT " + string.Join(",", Enumerable.Range(0, 400).Select(i => $"'' AS [{new string('x', 120)}{i}]"));
        Assert.Contains("column names", await Failure(names, Default with { MaxChars = 10_000 }));
    }

    [LiveFact]
    public async Task Returns_money()
    {
        var row = (await Run("""
            SELECT CAST('922337203685477.5807' AS money), CAST('-214748.3648' AS smallmoney), CAST(NULL AS money),
                   CAST(CAST(12.5 AS money) AS sql_variant), SUM(CAST(BASSAL AS money)) FROM dbo.EMPMST01
            """)).Rows[0];
        Assert.Equal([922337203685477.5807m, -214748.3648m, null, 12.5m, 3000m], row);
    }

    [LiveFact]
    public async Task Huge_cells_of_every_kind_are_dropped_whole()
    {
        var policy = Default with { MaxChars = 1000 };
        foreach (var cell in new[]
                 {
                     "REPLICATE(CAST(N'x' AS nvarchar(max)), 5000000)",
                     "CAST(REPLICATE(CAST('x' AS varchar(max)), 5000000) AS varbinary(max))",
                     "CAST('<a>' + REPLICATE(CAST('x' AS varchar(max)), 5000000) + '</a>' AS xml)",
                     "CAST(REPLICATE(CAST('x' AS varchar(max)), 5000000) AS text)",
                     "CAST(CAST(REPLICATE(CAST('x' AS varchar(max)), 5000000) AS varbinary(max)) AS image)",
                 })
        {
            var result = await Run($"SELECT 1, {cell}", policy);
            Assert.Empty(result.Rows);
            Assert.True(result.Truncated, cell);
        }
    }

    [LiveFact]
    public async Task Always_rolls_back()
    {
        // Run as sa on purpose: the reader could not write in the first place.
        var runner = new SqlServerQueryRunner(db.SaConnection);
        await runner.RunAsync("UPDATE dbo.SALHDR SET REMARK = N'changed'; SELECT 1", Default, default);
        await runner.RunAsync("SELECT DOCNO INTO dbo.LEFTOVER FROM dbo.SALHDR; SELECT 1", Default, default);
        Assert.Equal(0, await db.Scalar("SELECT COUNT(*) FROM dbo.SALHDR WHERE REMARK = N'changed'"));
        Assert.Equal(DBNull.Value, await db.Scalar("SELECT OBJECT_ID('dbo.LEFTOVER')") ?? DBNull.Value);
    }

    [LiveFact]
    public async Task Uses_the_session_settings()
    {
        var result = await Run("""
            SELECT transaction_isolation_level, lock_timeout, deadlock_priority, open_transaction_count, program_name
            FROM sys.dm_exec_sessions WHERE session_id = @@SPID
            """, Default with { LockTimeoutMs = 1234 });
        var row = result.Rows[0];
        Assert.Equal((short)2, row[0]);
        Assert.Equal(1234, row[1]);
        Assert.Equal(-5, row[2]);
        Assert.Equal("Docent", row[4]);
    }

    private const string Billion =
        "SELECT a.object_id FROM sys.all_columns a CROSS JOIN sys.all_columns b CROSS JOIN sys.all_columns c";

    [LiveFact]
    public async Task Stops_at_the_row_cap_without_reading_the_rest()
    {
        var clock = Stopwatch.StartNew();
        // A billion rows on purpose, so the cost limit is off here.
        var result = await Run(Billion, Default with { MaxRows = 7, QueryCostLimit = 0 });
        Assert.Equal(7, result.Rows.Count);
        Assert.True(result.Truncated);
        Assert.True(clock.ElapsedMilliseconds < 10_000);
        Assert.False((await Run("SELECT EMPNO FROM dbo.EMPMST01", Default with { MaxRows = 2 })).Truncated);
    }

    [LiveFact]
    public async Task Stops_at_the_character_cap_without_cutting_a_value()
    {
        var policy = Default with { MaxChars = 25 };
        var result = await Run("SELECT REPLICATE('a', 10) FROM sys.all_columns", policy);
        Assert.Equal(2, result.Rows.Count);
        Assert.All(result.Rows, r => Assert.Equal(10, ((string)r[0]!).Length));
        Assert.True(result.Truncated);

        var huge = await Run("SELECT REPLICATE(CAST('a' AS varchar(max)), 50000000)", policy);
        Assert.Empty(huge.Rows);
        Assert.True(huge.Truncated);
    }

    [LiveTheory]
    [InlineData("SELECT CAST(PANNO AS int) FROM dbo.EMPMST01 WHERE EMPNO = 2")]
    [InlineData("SELECT CONVERT(date, PANNO) FROM dbo.EMPMST01 WHERE EMPNO = 2")]
    [InlineData("SELECT CAST(PANNO AS uniqueidentifier) FROM dbo.EMPMST01 WHERE EMPNO = 2")]
    [InlineData("SELECT CAST(PANNO AS decimal(10,2)) FROM dbo.EMPMST01 WHERE EMPNO = 2")]
    [InlineData("SELECT CAST(PANNO AS varchar(10)) + 1 FROM dbo.EMPMST01")]
    [InlineData("SELECT CAST(PANNO AS xml).value('/a[1]', 'int'), CAST('<' + PANNO AS xml) FROM dbo.EMPMST01")]
    [InlineData("SELECT * FROM OPENJSON((SELECT PANNO FROM dbo.EMPMST01 WHERE EMPNO = 2))")]
    [InlineData("SELECT CAST(PANNO AS hierarchyid).ToString() FROM dbo.EMPMST01 WHERE EMPNO = 2")]
    [InlineData("SELECT CAST(PANNO AS int) FROM dbo.EMPMST01 ORDER BY EMPNO")]
    public async Task Errors_never_echo_values(string sql)
    {
        var message = await Failure(sql);
        Assert.DoesNotContain("CANARY", message);
        Assert.DoesNotContain("ABCDE", message);
    }

    [LiveFact]
    public async Task Errors_say_what_went_wrong()
    {
        Assert.Contains("converted", await Failure("SELECT CAST(PANNO AS int) FROM dbo.EMPMST01"));
        Assert.Contains("Division by zero", await Failure("SELECT 1/0"));
        Assert.Contains("column name", await Failure("SELECT NOPE FROM dbo.EMPMST01"));
        Assert.Contains("not allowed to read", await Failure("SELECT ACNO FROM hidden.BANKDTL"));
    }

    [LiveFact]
    public async Task Connection_failures_give_nothing_away()
    {
        var bad = new SqlConnectionStringBuilder(db.ReaderConnection) { Password = "Secret_Wrong_1!" }.ConnectionString;
        foreach (var connection in new[] { bad, "Server=no-such-host-zz;Connect Timeout=2", "Nonsense=Secret_Wrong_1!" })
        {
            var error = await Assert.ThrowsAsync<QueryFailedException>(() =>
                new SqlServerQueryRunner(connection).RunAsync("SELECT 1", Default, default));
            Assert.DoesNotContain("Secret", error.Message);
            Assert.DoesNotContain("no-such-host", error.Message);
            Assert.DoesNotContain(db.Login, error.Message);
            Assert.Null(error.InnerException);
        }
    }

    [LiveTheory]
    [InlineData("WAITFOR DELAY '00:00:30'; SELECT 1 /*marker_wait*/", "marker_wait")]
    // Four copies: with three, a fast machine finished inside the limit on SQL Server 2017.
    [InlineData("SELECT COUNT_BIG(*) FROM sys.all_columns a CROSS JOIN sys.all_columns b CROSS JOIN sys.all_columns c CROSS JOIN sys.all_columns d /*marker_cpu*/", "marker_cpu")]
    // A row arrives at once, then nothing: the per-read timeout alone would not catch a slow trickle.
    [InlineData("SELECT 1; WAITFOR DELAY '00:00:30' /*marker_late*/", "marker_late")]
    public async Task A_timeout_stops_the_query_on_the_server(string sql, string marker)
    {
        var clock = Stopwatch.StartNew();
        var message = await Failure(sql, Default with { TimeoutMs = 1000, QueryCostLimit = 0 });
        Assert.Contains("longer than 1000 ms", message);
        Assert.True(clock.ElapsedMilliseconds < 8000, $"took {clock.ElapsedMilliseconds} ms");
        await AssertNotRunning(marker);
    }

    [LiveFact]
    public async Task Cancelling_stops_the_query()
    {
        using var cancel = new CancellationTokenSource(500);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new SqlServerQueryRunner(db.ReaderConnection)
            .RunAsync("WAITFOR DELAY '00:00:30'; SELECT 1 /*marker_cancel*/", Default, cancel.Token));
        await AssertNotRunning("marker_cancel");
    }

    [LiveFact]
    public async Task Gives_up_on_a_locked_table()
    {
        await using var writer = new SqlConnection(db.SaConnection);
        await writer.OpenAsync();
        await using var transaction = (SqlTransaction)await writer.BeginTransactionAsync();
        await using (var update = new SqlCommand("UPDATE dbo.SALHDR SET REMARK = N'held'", writer, transaction))
            await update.ExecuteNonQueryAsync();

        // With snapshot reads off (the default here) READ COMMITTED waits for the writer.
        Assert.Contains("locked", await Failure("SELECT REMARK FROM dbo.SALHDR", Default with { LockTimeoutMs = 300 }));
        await transaction.RollbackAsync();
    }

    private async Task AssertNotRunning(string marker)
    {
        Assert.Equal(0, await db.Scalar($"""
            SELECT COUNT(*) FROM sys.dm_exec_requests r CROSS APPLY sys.dm_exec_sql_text(r.sql_handle) t
            WHERE r.session_id <> @@SPID AND t.text LIKE '%{marker}%'
            """));
    }
}
