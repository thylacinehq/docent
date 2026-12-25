using Docent.Core;
using Docent.Server;

namespace Docent.Server.Tests;

public class AuditLogTests : IDisposable
{
    private readonly TempDir _dir = new();
    private string LogPath => _dir.File("audit.jsonl");
    public void Dispose() => _dir.Dispose();

    private static AuditEntry Entry(string sql = "SELECT 1") =>
        new(DateTimeOffset.UtcNow, "u via c", sql, true, null, ["dbo.Customer"], 1, 5);

    private async Task WriteAsync(int count)
    {
        var log = new AuditLog(LogPath);
        for (var i = 0; i < count; i++) await log.AppendAsync(Entry($"SELECT {i}"), default);
    }

    private Task<AuditVerification> VerifyAsync() => AuditLog.VerifyAsync(LogPath, default);

    [Fact]
    public async Task Intact_log_verifies_including_long_and_non_latin_lines()
    {
        var log = new AuditLog(LogPath);
        await log.AppendAsync(Entry("SELECT N'नमस्ते\n\r'"), default);
        await log.AppendAsync(Entry(new string('x', 50_000)), default);
        await log.AppendAsync(Entry(), default);
        var result = await VerifyAsync();
        Assert.True(result.Ok, result.Message);
        Assert.Equal(3, result.Entries);
        Assert.Equal(3, File.ReadAllLines(LogPath).Length);
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("remove-middle")]
    [InlineData("remove-first")]
    [InlineData("remove-last")]
    [InlineData("remove-all")]
    [InlineData("reorder")]
    [InlineData("duplicate")]
    [InlineData("cut-mid-line")]
    [InlineData("crlf")]
    [InlineData("delete-log")]
    [InlineData("delete-head")]
    public async Task Damage_is_detected(string how)
    {
        await WriteAsync(3);
        var lines = File.ReadAllLines(LogPath).ToList();
        void Save() => File.WriteAllText(LogPath, string.Concat(lines.Select(l => l + "\n")));
        switch (how)
        {
            case "edit": lines[1] = lines[1].Replace("SELECT 1", "SELECT 9"); Save(); break;
            case "remove-middle": lines.RemoveAt(1); Save(); break;
            case "remove-first": lines.RemoveAt(0); Save(); break;
            case "remove-last": lines.RemoveAt(2); Save(); break;
            case "remove-all": lines.Clear(); Save(); break;
            case "reorder": (lines[0], lines[1]) = (lines[1], lines[0]); Save(); break;
            case "duplicate": lines.Add(lines[2]); Save(); break;
            case "cut-mid-line": File.WriteAllText(LogPath, File.ReadAllText(LogPath)[..^20]); break;
            case "crlf": File.WriteAllText(LogPath, File.ReadAllText(LogPath).Replace("\n", "\r\n")); break;
            case "delete-log": File.Delete(LogPath); break;
            case "delete-head": File.Delete(LogPath + ".head"); break;
        }
        Assert.False((await VerifyAsync()).Ok);
    }

    [Fact]
    public async Task Appending_after_truncation_is_refused_so_it_cannot_be_hidden()
    {
        await WriteAsync(3);
        File.WriteAllText(LogPath, string.Concat(File.ReadAllLines(LogPath).Take(2).Select(l => l + "\n")));
        await Assert.ThrowsAsync<AuditException>(() => new AuditLog(LogPath).AppendAsync(Entry(), default));
        Assert.False((await VerifyAsync()).Ok);
    }

    [Fact]
    public async Task A_head_left_behind_by_a_crash_is_accepted()
    {
        await WriteAsync(2);
        var head = File.ReadAllText(LogPath + ".head");
        await WriteAsync(1);
        File.WriteAllText(LogPath + ".head", head);
        Assert.True((await VerifyAsync()).Ok);
        await WriteAsync(1);
        Assert.Equal(4, (await VerifyAsync()).Entries);
    }

    [Fact]
    public async Task Concurrent_writers_keep_one_chain()
    {
        await Task.WhenAll(Enumerable.Range(0, 8).Select(w => Task.Run(async () =>
        {
            var log = new AuditLog(LogPath);
            for (var i = 0; i < 25; i++) await log.AppendAsync(Entry($"writer {w} call {i}"), default);
        })));
        var result = await VerifyAsync();
        Assert.True(result.Ok, result.Message);
        Assert.Equal(200, result.Entries);
    }

    [Fact]
    public async Task Files_are_private_to_the_owner()
    {
        if (OperatingSystem.IsWindows()) return;
        File.WriteAllText(LogPath, "");
        File.SetUnixFileMode(LogPath, (UnixFileMode)0b110_110_110);
        await WriteAsync(1);
        foreach (var f in new[] { LogPath, LogPath + ".head", LogPath + ".lock" })
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(f));
    }
}
