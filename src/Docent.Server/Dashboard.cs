using System.Text;
using System.Text.Json;
using Docent.Core;

namespace Docent.Server;

/// <summary>One audit line. Line is its position in the file; Entry is null when it cannot be read.</summary>
internal sealed record DashboardRow(long Line, AuditEntry? Entry, bool Verified);

/// <summary>Everything the page shows. Totals cover the whole log; Rows holds only the newest.</summary>
internal sealed record DashboardData(
    AuditVerification? Audit,
    IReadOnlyList<DashboardRow> Rows,
    long Lines,
    long Queries,
    long Failed,
    long Refused,
    long Lookups,
    long Unreadable,
    Policy Policy,
    Engine Engine = Engine.SqlServer);

/// <summary>`docent dashboard`: an HTML page written from the audit log and the policy. No database, no server.</summary>
internal static class Dashboard
{
    public const int MaxRows = 200;
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(1);
    /// <summary>A change that keeps a file's size and time is still found by checking again this often.</summary>
    private static readonly TimeSpan Recheck = TimeSpan.FromSeconds(15);

    public static async Task<int> RunAsync(
        Dictionary<string, string> options, bool watch, Components components, CliContext io, CancellationToken ct)
    {
        if (!options.TryGetValue("--config", out var configPath))
            throw new ConfigException("--config <docent.yaml> is required.");
        configPath = Path.GetFullPath(configPath);
        var config = ConfigLoader.Load(configPath, components.PiiPacks);
        var target = Path.GetFullPath(options.GetValueOrDefault("--out")
            ?? Path.Combine(Path.GetDirectoryName(configPath)!, "docent-dashboard.html"));
        CheckTarget(target, configPath, config);

        var data = await ReadAsync(config, ct);
        Write(target, DashboardPage.Render(data, DateTimeOffset.Now, live: watch));
        io.Output.WriteLine($"Dashboard written to {target}");
        if (!watch) return data.Audit is { Ok: false } ? Cli.Unsafe : Cli.Ok;

        io.Output.WriteLine("Open it in a browser. It is rewritten when the log changes. Press Ctrl+C to stop.");
        var stamp = Stamp(configPath, config);
        var written = Environment.TickCount64;
        string? problem = null;
        try
        {
            while (true)
            {
                await Task.Delay(Poll, ct);
                var now = Stamp(configPath, config);
                if (now == stamp && problem is null && Environment.TickCount64 - written < Recheck.TotalMilliseconds)
                    continue;
                try
                {
                    config = ConfigLoader.Load(configPath, components.PiiPacks);
                    CheckTarget(target, configPath, config);
                    data = await ReadAsync(config, ct);
                    Write(target, DashboardPage.Render(data, DateTimeOffset.Now, live: true));
                    stamp = now;
                    written = Environment.TickCount64;
                    problem = null;
                }
                // A half-saved config or a browser holding the file: keep the last page and try again.
                catch (Exception ex) when (ex is ConfigException or IOException or UnauthorizedAccessException)
                {
                    if (problem != ex.Message) io.Error.WriteLine("docent: page not updated: " + ex.Message);
                    problem = ex.Message;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // So the page left on screen does not claim to be live.
            Write(target, DashboardPage.Render(data, DateTimeOffset.Now, live: false));
            return Cli.Ok;
        }
    }

    /// <summary>Never writes over the log, the config or any file this command did not make.</summary>
    private static void CheckTarget(string target, string configPath, DocentConfig config)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string?[] taken =
        [
            configPath, config.DictionaryFile, config.AuditFile, config.AuditFile + ".head",
            config.AuditFile + ".head.tmp", config.AuditFile + ".lock",
        ];
        if (taken.Any(t => t is not null && string.Equals(t, target, comparison)))
            throw new ConfigException("--out must not be the config, the dictionary or an audit log file.");
        if (!File.Exists(target)) return;
        var start = new char[DashboardPage.Start.Length];
        using var reader = new StreamReader(target, Encoding.UTF8);
        if (reader.ReadBlock(start) != start.Length || new string(start) != DashboardPage.Start)
            throw new ConfigException($"{target} exists and is not a Docent dashboard, so it is left as it is.");
    }

    /// <summary>Readable by the current user only, like the audit log, and replaced in one step.</summary>
    private static void Write(string target, string html)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temp = $"{target}.{Path.GetRandomFileName()}.tmp";
        try
        {
            using (var stream = AuditLog.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                stream.Write(Encoding.UTF8.GetBytes(html));
            File.Move(temp, target, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    private static string Stamp(string configPath, DocentConfig config) => string.Join('|',
        new[] { configPath, config.AuditFile, config.AuditFile + ".head" }.Select(path =>
        {
            var file = new FileInfo(path);
            return file.Exists ? $"{file.Length}@{file.LastWriteTimeUtc.Ticks}" : "-";
        }));

    internal static async Task<DashboardData> ReadAsync(DocentConfig config, CancellationToken ct)
    {
        var newest = new Queue<(long Line, AuditEntry? Entry)>();
        long lines = 0, queries = 0, failed = 0, refused = 0, lookups = 0, unreadable = 0, paired = 0;
        // Queries whose intent has been read and whose outcome has not: still running, or cut off.
        var open = new Dictionary<string, (long Line, AuditEntry? Entry)>();
        AuditVerification? audit = null;
        if (File.Exists(config.AuditFile) || File.Exists(config.AuditFile + ".head"))
            audit = await AuditLog.ReadAsync(config.AuditFile, text =>
            {
                var entry = Parse(text);
                lines++;
                if (entry is { Phase: "intent", Call: { } started })
                {
                    open[started] = (lines, entry);
                    return;
                }
                // An intent and its outcome are one entry on the page.
                if (entry?.Call is { } ended && open.Remove(ended)) paired++;
                if (entry is null) unreadable++;
                else if (entry.Phase == "repair") { }
                else if (!entry.Allowed) refused++;
                else if (IsLookup(entry.Sql)) lookups++;
                else
                {
                    queries++;
                    if (entry.Reason is not null) failed++;
                }
                newest.Enqueue((lines, entry));
                if (newest.Count > MaxRows) newest.Dequeue();
            }, ct);

        queries += open.Count;
        failed += open.Count;
        var unfinished = open.Values.Select(o => (o.Line, Entry: (AuditEntry?)(o.Entry! with
        {
            Reason = "No outcome is recorded: the query is still running, or Docent stopped during it.",
        })));
        var rows = newest.Concat(unfinished).OrderByDescending(r => r.Line).Take(MaxRows);

        var good = audit is null ? 0 : audit.Ok ? long.MaxValue : audit.Entries;
        return new DashboardData(audit,
            [.. rows.Select(r => new DashboardRow(r.Line, r.Entry, r.Line <= good))],
            lines - paired, queries, failed, refused, lookups, unreadable, config.Policy, config.Engine);
    }

    /// <summary>
    /// list_tables and describe_table are logged as a one-line SQL comment. A query with a line break
    /// is always shown as SQL, so a leading comment cannot pass it off as a look-up.
    /// </summary>
    internal static bool IsLookup(string sql) =>
        (sql.StartsWith("-- list_tables", StringComparison.Ordinal)
            || sql.StartsWith("-- describe_table ", StringComparison.Ordinal))
        && sql.AsSpan().IndexOfAny("\r\n\u0085\u2028\u2029") < 0;

    private static AuditEntry? Parse(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var e = doc.RootElement;
            string Text(string name) => e.GetProperty(name).GetString() ?? "";
            string? Optional(string name) => e.TryGetProperty(name, out var v) ? v.GetString() : null;
            return new AuditEntry(
                e.GetProperty("time").GetDateTimeOffset(),
                Text("client"),
                Text("sql"),
                e.GetProperty("allowed").GetBoolean(),
                e.GetProperty("reason").GetString(),
                [.. e.GetProperty("tables").EnumerateArray().Select(t => t.GetString() ?? "")],
                e.GetProperty("rows").GetInt32(),
                e.GetProperty("duration_ms").GetInt64())
            {
                Phase = Optional("phase"),
                Call = Optional("call"),
            };
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }
}
