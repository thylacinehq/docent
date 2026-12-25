using Docent.Core;
using Docent.Server;

namespace Docent.Attack.Tests;

/// <summary>Someone with file access edits the log to hide what was asked.</summary>
public sealed class AuditTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"docent-attack-{Guid.NewGuid():N}.jsonl");
    public void Dispose() => File.Delete(_path);

    private async Task<string[]> Write()
    {
        var log = new AuditLog(_path);
        foreach (var sql in new[] { "SELECT 1", "SELECT * FROM hr.Payroll", "SELECT 3\n{\"forged\":true}" })
            await log.AppendAsync(new(DateTimeOffset.UnixEpoch, "c", sql, true, null, [], 1, 1), default);
        return File.ReadAllLines(_path);
    }

    private async Task Detects(Func<string[], IEnumerable<string>> tamper)
    {
        var lines = await Write();
        Assert.True((await AuditLog.VerifyAsync(_path, default)).Ok, "untouched log does not verify");
        File.WriteAllLines(_path, tamper(lines));
        Assert.False((await AuditLog.VerifyAsync(_path, default)).Ok, "tampering not detected");
    }

    [Fact] public Task Edited_entry() => Detects(l => [l[0], l[1].Replace("hr.Payroll", "dbo.Orders"), l[2]]);
    [Fact] public Task Removed_middle_entry() => Detects(l => [l[0], l[2]]);
    [Fact] public Task Removed_first_entry() => Detects(l => [l[1], l[2]]);
    [Fact] public Task Reordered_entries() => Detects(l => [l[1], l[0], l[2]]);
    [Fact] public Task Replayed_entry() => Detects(l => [.. l, l[0]]);
    [Fact] public async Task Sql_with_newlines_cannot_forge_a_line() => Assert.Equal(3, (await Write()).Length);
}
