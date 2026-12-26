using System.Text;
using System.Text.Json;
using Docent.Core;
using Docent.Server;

namespace Docent.Server.Tests;

/// <summary>What has to hold when there is a lot of data, a lot of callers or a failing disk.</summary>
public sealed class LoadTests
{
    private static AuditEntry Entry(string sql = "SELECT 1") =>
        new(DateTimeOffset.UtcNow, "tester", sql, true, null, ["dbo.T"], 1, 1);

    private static async Task<AuditLog> LogWith(TempDir dir, int entries)
    {
        var log = new AuditLog(dir.File("audit.jsonl"));
        for (var i = 0; i < entries; i++) await log.AppendAsync(Entry(), default);
        return log;
    }

    private static Task<AuditVerification> Verify(AuditLog log) => AuditLog.VerifyAsync(log.FilePath, default);
    private static Task<AuditVerification> Repair(AuditLog log) => AuditLog.RepairAsync(log.FilePath, "operator", default);

    [Fact]
    public async Task Callers_at_the_same_time_are_all_recorded_once()
    {
        using var dir = new TempDir();
        var one = new AuditLog(dir.File("audit.jsonl"));
        var two = new AuditLog(dir.File("audit.jsonl")); // as a second process would
        await Task.WhenAll(Enumerable.Range(0, 2000)
            .Select(i => Task.Run(() => (i % 2 == 0 ? one : two).AppendAsync(Entry($"SELECT {i}"), default))));

        Assert.Equal(2000, (await Verify(one)).Entries);
        Assert.True((await Verify(one)).Ok);
        Assert.Equal(2000, File.ReadLines(one.FilePath).Select(l => JsonDocument.Parse(l).RootElement.GetProperty("sql").GetString()).Distinct().Count());
    }

    [Fact]
    public async Task A_write_that_fails_leaves_no_part_behind_and_the_next_one_works()
    {
        using var dir = new TempDir();
        var log = await LogWith(dir, 2);
        var before = File.ReadAllBytes(log.FilePath);

        log.BeforeFlush = () => throw new IOException("No space left on device");
        await Assert.ThrowsAsync<IOException>(() => log.AppendAsync(Entry(), default));
        Assert.Equal(before, File.ReadAllBytes(log.FilePath));
        Assert.True((await Verify(log)).Ok);

        log.BeforeFlush = null;
        await log.AppendAsync(Entry(), default);
        Assert.Equal(3, (await Verify(log)).Entries);
    }

    [Theory]
    [InlineData("{\"se")]
    [InlineData("{\"seq\":4,\"time\":\"2026-01-01T00:00:00\",\"client\":\"x")]
    [InlineData("\0\0\0\0")]
    public async Task An_incomplete_last_line_is_removed_only_on_request_and_the_removal_is_recorded(string tail)
    {
        using var dir = new TempDir();
        var log = await LogWith(dir, 3);
        File.AppendAllText(log.FilePath, tail);

        Assert.Contains("repair-audit", (await Verify(log)).Message);
        var wedged = await Assert.ThrowsAsync<AuditException>(() => log.AppendAsync(Entry(), default));
        Assert.Contains("repair-audit", wedged.Message);
        Assert.False((await log.OpenAndVerifyAsync(default)).Ok); // serve does not repair by itself

        var repaired = await Repair(log);
        Assert.True(repaired.Ok, repaired.Message);
        Assert.Equal(4, repaired.Entries);
        var note = File.ReadLines(log.FilePath).Last();
        Assert.Contains("-- repair-audit: removed", note);
        Assert.Contains("\"phase\":\"repair\"", note);
        var kept = Assert.Single(Directory.GetFiles(dir.Path, "audit.jsonl.removed-*"));
        Assert.Equal(Encoding.UTF8.GetBytes(tail), File.ReadAllBytes(kept));
        await log.AppendAsync(Entry(), default);
        Assert.True((await Verify(log)).Ok);
    }

    [Fact]
    public async Task Repair_refuses_anything_an_interrupted_write_does_not_leave()
    {
        using var dir = new TempDir();
        var log = await LogWith(dir, 3);
        var good = File.ReadAllBytes(log.FilePath);

        async Task Refused(byte[] content)
        {
            File.WriteAllBytes(log.FilePath, content);
            var result = await Repair(log);
            Assert.False(result.Ok, result.Message);
            Assert.Equal(content, File.ReadAllBytes(log.FilePath));
        }

        // A recorded entry cut short: the head still covers it.
        await Refused(good[..^10]);
        // Something else added.
        await Refused([.. good, .. "junk"u8]);
        // An edited line with a partial one after it.
        var edited = (byte[])good.Clone();
        edited[Array.IndexOf(edited, (byte)'S')] = (byte)'s';
        await Refused([.. edited, .. "{\"seq\":4,"u8]);
        // No head record to check against.
        File.Delete(log.FilePath + ".head");
        await Refused([.. good, .. "{\"seq\":4,"u8]);
    }

    [Fact]
    public async Task A_repair_that_cannot_be_recorded_changes_nothing_on_a_whole_log()
    {
        using var dir = new TempDir();
        var log = await LogWith(dir, 1);
        var result = await Repair(log);
        Assert.True(result.Ok);
        Assert.StartsWith("Nothing to repair", result.Message);
        Assert.Single(File.ReadLines(log.FilePath));
    }

    [Fact]
    public async Task The_log_can_be_written_while_it_is_being_read()
    {
        using var dir = new TempDir();
        var log = await LogWith(dir, 3);
        var seen = 0;
        var result = await AuditLog.ReadAsync(log.FilePath, _ =>
        {
            seen++;
            // Would time out if the reader held the lock.
            Assert.True(log.AppendAsync(Entry(), default).Wait(TimeSpan.FromSeconds(5)));
        }, default);
        Assert.Equal((true, 3L, 3), (result.Ok, result.Entries, seen));
        Assert.Equal(6, (await Verify(log)).Entries);
    }

    [Fact]
    public async Task The_intent_is_recorded_before_the_query_runs()
    {
        await using var h = await Harness.StartAsync();
        h.Runner.Before = _ =>
        {
            var intent = Assert.Single(h.Audit.All);
            Assert.Equal(("intent", "SELECT Name FROM dbo.Customer"), (intent.Phase, intent.Sql));
            return Task.CompletedTask;
        };
        var (_, error) = await h.CallAsync("run_readonly_query", ("sql", "SELECT Name FROM dbo.Customer"));
        Assert.False(error);
        Assert.Equal(2, h.Audit.All.Count);
        Assert.Equal(h.Audit.All[0].Call, h.Audit.All[1].Call);
    }

    [Fact]
    public async Task A_query_whose_intent_cannot_be_recorded_is_not_run()
    {
        await using var h = await Harness.StartAsync();
        h.Audit.Fail = true;
        var (_, error) = await h.CallAsync("run_readonly_query", ("sql", "SELECT 1"));
        Assert.True(error);
        Assert.Equal(0, h.Runner.Calls);
    }

    [Fact]
    public async Task One_query_more_than_allowed_is_refused_as_busy()
    {
        await using var h = await Harness.StartAsync(new Policy { MaxConcurrentQueries = 2 });
        var release = new TaskCompletionSource();
        h.Runner.Before = ct => release.Task.WaitAsync(ct);
        var running = new[] { Query(), Query() };
        while (h.Runner.Calls < 2) await Task.Delay(5);

        var (text, error) = await Query();
        Assert.True(error);
        Assert.Contains("busy: 2 queries", text);
        Assert.Equal(2, h.Runner.Calls);
        release.SetResult();
        Assert.All(await Task.WhenAll(running), r => Assert.False(r.Error));
        Assert.False((await Query()).Error);

        Task<(string Text, bool Error)> Query() => h.CallAsync("run_readonly_query", ("sql", "SELECT 1"));
    }

    [Fact]
    public async Task Stopping_the_server_records_what_was_running()
    {
        await using var h = await Harness.StartAsync();
        h.Runner.Before = ct => Task.Delay(Timeout.Infinite, ct);
        var call = h.CallAsync("run_readonly_query", ("sql", "SELECT 1"));
        while (h.Runner.Calls < 1) await Task.Delay(5);

        await h.StopServerAsync();
        var entry = Assert.Single(h.Audit.Entries);
        Assert.Equal("The query was cancelled.", entry.Reason);
        _ = call.ContinueWith(t => _ = t.Exception);
    }

    [Fact]
    public async Task A_refused_query_is_stored_as_its_start_and_a_hash()
    {
        await using var h = await Harness.StartAsync();
        h.Gate.Decision = GateDecision.Reject("no " + new string('r', 50_000));
        var sql = "DELETE " + new string('x', 90_000);
        await h.CallAsync("run_readonly_query", ("sql", sql));

        var entry = Assert.Single(h.Audit.Entries);
        Assert.StartsWith("DELETE xxx", entry.Sql);
        Assert.True(entry.Sql.Length < DocentTools.MaxRejectedText + 150);
        Assert.Contains($"{sql.Length} characters, sha256 " + Convert.ToHexStringLower(
            System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(sql))), entry.Sql);
        Assert.True(entry.Reason!.Length < DocentTools.MaxRejectedText + 150);
    }

    [Fact]
    public async Task A_reply_too_large_to_send_is_not_recorded_as_sent()
    {
        await using var h = await Harness.StartAsync();
        h.Runner.Result = () => new(["a"], [new object?[] { new string('x', 4_100_000) }], false, 1);
        var (text, error) = await h.CallAsync("run_readonly_query", ("sql", "SELECT 1"));
        Assert.True(error);
        Assert.Contains("too large", text);
        var entry = Assert.Single(h.Audit.Entries);
        Assert.Equal((0, true), (entry.Rows, entry.Reason!.Contains("too large")));
    }

    [Fact]
    public void Empty_values_and_names_cost_something_and_columns_are_capped()
    {
        Assert.Equal(ResultBudget.Least, ResultBudget.Charge(0));
        var policy = new Policy { MaxChars = 1000, MaxColumns = 3 };
        Assert.Equal(1000 - 4 - 4 - 10, ResultBudget.AfterColumns(policy, ["", "a", new string('n', 10)]));
        Assert.Contains("at most 3", Assert.Throws<QueryFailedException>(
            () => ResultBudget.AfterColumns(policy, ["a", "b", "c", "d"])).Message);
        Assert.Contains("column names", Assert.Throws<QueryFailedException>(
            () => ResultBudget.AfterColumns(policy, [new string('n', 2000)])).Message);
    }

    [Fact]
    public async Task A_request_line_over_the_limit_is_dropped_and_answered()
    {
        var long_ = "{\"jsonrpc\":\"2.0\",\"id\":7,\"method\":\"tools/call\",\"params\":\"" + new string('x', 300_000) + "\"}";
        var input = new MemoryStream(Encoding.UTF8.GetBytes($"short\n{long_}\n{new string('y', 2000)}\nafter\nlast"));
        var dropped = 0;
        await using var lines = new RequestLines(input, 1000, () => { dropped++; return Task.CompletedTask; });
        var text = await new StreamReader(lines).ReadToEndAsync();

        Assert.Equal("short\n{\"jsonrpc\":\"2.0\",\"id\":7,\"method\":\"docent/request-longer-than-1000-bytes\"}\nafter\nlast", text);
        Assert.Equal(2, dropped);
    }

    [Theory]
    [InlineData("""{"method":"tools/call","params":{"sql":"PAD"},"jsonrpc":"2.0","id":12}""", "12")]
    [InlineData("""{"method":"tools/call","params":{"sql":"PAD"},"id":"a-1","jsonrpc":"2.0"}""", "\"a-1\"")]
    [InlineData("""{"method":"tools/call","params":{"sql":"PAD","id":5}}""", null)]
    public async Task An_id_at_the_end_of_a_dropped_line_is_answered(string shape, string? id)
    {
        var line = shape.Replace("PAD", new string('x', 200_000));
        var input = new MemoryStream(Encoding.UTF8.GetBytes(line + "\nafter\n"));
        await using var lines = new RequestLines(input, 1000, () => Task.CompletedTask);
        var text = await new StreamReader(lines).ReadToEndAsync();

        var answer = id is null ? ""
            : $$"""{"jsonrpc":"2.0","id":{{id}},"method":"docent/request-longer-than-1000-bytes"}""" + "\n";
        Assert.Equal(answer + "after\n", text);
    }

    [Fact]
    public async Task The_activity_page_counts_each_query_once_and_shows_one_with_no_outcome()
    {
        using var dir = new TempDir();
        var log = new AuditLog(dir.File("docent-audit.jsonl"));
        await log.AppendAsync(Entry("SELECT 1") with { Phase = "intent", Call = "a" }, default);
        await log.AppendAsync(Entry("SELECT 1") with { Call = "a" }, default);
        await log.AppendAsync(Entry("SELECT 2") with { Phase = "intent", Call = "b" }, default);

        var data = await Dashboard.ReadAsync(new DocentConfig(new Policy(), "X", log.FilePath, null), default);

        Assert.Equal((2L, 1L, 2L), (data.Queries, data.Failed, data.Lines));
        Assert.Equal(["SELECT 2", "SELECT 1"], data.Rows.Select(r => r.Entry!.Sql));
        Assert.Contains("No outcome", data.Rows[0].Entry!.Reason);
    }
}
