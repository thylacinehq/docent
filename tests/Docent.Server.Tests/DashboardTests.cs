using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Docent.Core;
using Docent.Server;

namespace Docent.Server.Tests;

public class DashboardTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly StringWriter _out = new();
    private readonly StringWriter _err = new();
    public void Dispose() => _dir.Dispose();

    private string Audit => _dir.File("docent-audit.jsonl");
    private string Page => _dir.File("docent-dashboard.html");

    private string Config(string yaml = "{}")
    {
        var path = _dir.File("docent.yaml");
        File.WriteAllText(path, yaml);
        return path;
    }

    // No connection string and no database: the dashboard needs neither.
    private Task<int> RunAsync(CancellationToken ct, params string[] args) => Cli.RunAsync(
        args, new Components(new FakeGate(), new FakeMasker(), (_, _) => throw new InvalidOperationException(),
            (_, _) => throw new InvalidOperationException(), _ => throw new InvalidOperationException(),
            (_, _, _, _) => "", ["india", "uae"]),
        new CliContext(new StringReader(""), _out, _err, _ => null), ct);

    private Task<int> RunAsync(params string[] extra) =>
        RunAsync(default, ["dashboard", "--config", _dir.File("docent.yaml"), .. extra]);

    private Task Log(string sql, bool allowed = true, string? reason = null, string client = "asha via claude 1.0") =>
        new AuditLog(Audit).AppendAsync(
            new(DateTimeOffset.UtcNow, client, sql, allowed, reason, ["dbo.Customer"], 3, 12), default);

    private string Read() => File.ReadAllText(Page);

    [Fact]
    public async Task Shows_an_intact_log_with_totals_newest_first()
    {
        Config("deny_tables: [dbo.Payroll]\nmask_columns: [dbo.Customer.Phone]\nmax_rows: 77");
        await Log("-- list_tables");
        await Log("SELECT First FROM dbo.Customer");
        await Log("DELETE FROM dbo.Customer", false, "only SELECT is allowed; write one SELECT");
        await Log("SELECT Last FROM dbo.Customer", true, "The query took too long.");

        Assert.Equal(Cli.Ok, await RunAsync());

        var page = Read();
        Assert.Contains("The record is intact.", page);
        Assert.Contains("<strong>2</strong> queries allowed<small>1 of them did not finish</small>", page);
        Assert.Contains("<strong>1</strong> refused", page);
        Assert.Contains("<strong>1</strong> look-up<small>", page);
        Assert.Contains("Only reading is allowed.", page);
        Assert.Contains("asha via claude 1.0", page);
        Assert.Contains("12 ms", page);
        Assert.Contains("dbo.Payroll", page);
        Assert.Contains("<code><b>dbo.Customer</b></code> <code>Phone</code>", page);
        Assert.Contains("<dd>77</dd>", page);
        Assert.True(page.IndexOf("SELECT Last", StringComparison.Ordinal) < page.IndexOf("SELECT First", StringComparison.Ordinal));
        Assert.DoesNotContain("not verified", page);
        Assert.DoesNotContain("http-equiv=\"refresh\"", page);
    }

    [Fact]
    public async Task Says_the_chain_is_broken_and_marks_what_cannot_be_trusted()
    {
        Config();
        await Log("SELECT 1");
        await Log("SELECT 2");
        await Log("SELECT 3");
        File.WriteAllText(Audit, File.ReadAllText(Audit).Replace("SELECT 2", "SELECT 9"));

        Assert.Equal(Cli.Unsafe, await RunAsync());

        var page = Read();
        Assert.Contains("The record has been altered.", page);
        Assert.Contains("TAMPERED: line 2", page);
        Assert.Equal(2, Regex.Count(page, "<li class=\"ran unverified\">"));
        Assert.Equal(1, Regex.Count(page, "<li class=\"ran\">"));
    }

    [Fact]
    public async Task Lines_cut_from_the_end_are_reported()
    {
        Config();
        await Log("SELECT 1");
        await Log("SELECT 2");
        File.WriteAllLines(Audit, File.ReadAllLines(Audit)[..1]);
        await RunAsync();
        Assert.Contains("Part of the record is missing.", Read());
    }

    [Fact]
    public async Task An_unreadable_line_is_shown_as_such()
    {
        Config();
        await Log("SELECT 1");
        File.AppendAllText(Audit, "<script>junk\n");
        await RunAsync();
        var page = Read();
        Assert.Contains("Line 2 of the log cannot be read.", page);
        Assert.DoesNotContain("<script", page);
    }

    [Fact]
    public async Task No_log_yet_is_not_called_broken()
    {
        Config();
        Assert.Equal(Cli.Ok, await RunAsync());
        Assert.Contains("No activity yet.", Read());
        Assert.False(File.Exists(Audit));
    }

    [Theory]
    [InlineData("<script>alert(1)</script>")]
    [InlineData("</pre></li></ol><img src=x onerror=alert(1)>")]
    [InlineData("\"><meta http-equiv=\"refresh\" content=\"0;url=https://evil.example\">")]
    [InlineData("</style><style>*{display:none}</style>")]
    public async Task Attacker_text_is_encoded_everywhere(string attack)
    {
        Config();
        await Log("SELECT '" + attack + "'", client: attack);
        await Log(attack, false, $"unknown column '{attack}'", attack);
        await Log("-- describe_table " + attack);
        await Log("-- list_tables filter=" + attack);
        await RunAsync();

        var page = Read();
        Assert.DoesNotContain(attack, page);
        Assert.Contains("&lt;", page);
        // The only tags are the ones the page makes itself.
        var tags = Regex.Matches(page, "<([a-z0-9]+)").Select(m => m.Groups[1].Value).Distinct();
        Assert.Empty(tags.Except(
        [
            "html", "head", "meta", "title", "style", "body", "header", "p", "b", "span", "section", "h1", "h2", "h3",
            "code", "strong", "small", "main", "ol", "ul", "li", "time", "pre", "aside", "dl", "div", "dt", "dd",
        ]));
        Assert.Equal(4, Regex.Count(page, "<meta "));
    }

    [Fact]
    public async Task Invisible_and_reordering_characters_are_written_out()
    {
        Config();
        await Log("SELECT 1 -- \u202Eredro\u200B\0", client: "eve\u2066");
        await RunAsync();
        var page = Read();
        Assert.Contains("\\u{202E}redro\\u{200B}\\u{0000}", page);
        Assert.Contains("eve\\u{2066}", page);
        Assert.DoesNotContain('\u202E', page);
        Assert.DoesNotContain('\0', page);
    }

    [Fact]
    public async Task The_policy_allows_only_its_own_style()
    {
        Config();
        await Log("SELECT 1");
        await RunAsync();
        var page = Read();
        var style = Regex.Match(page, "<style>(.*?)</style>", RegexOptions.Singleline).Groups[1].Value;
        var hash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(style)));
        Assert.Contains($"content=\"default-src 'none'; style-src 'sha256-{hash}'; base-uri 'none'; form-action 'none'\"", page);
        Assert.DoesNotContain("unsafe-inline", page);
        foreach (var banned in new[] { "<script", "<link", "<img", "<form", "<a ", " style=", "@import", "url(", "http://", "https://" })
            Assert.DoesNotContain(banned, page, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_query_that_starts_like_a_look_up_is_still_shown_as_sql()
    {
        Config();
        await Log("-- list_tables\nSELECT Secret FROM dbo.Customer");
        await RunAsync();
        Assert.Contains("SELECT Secret", Read());
        Assert.Contains("<strong>1</strong> query allowed", Read());
    }

    [Fact]
    public async Task Only_the_newest_entries_are_listed_but_all_are_counted()
    {
        Config();
        for (var i = 0; i < 205; i++) await Log($"SELECT {i} AS n{new string('x', i == 204 ? 5000 : 0)}");
        await RunAsync();
        var page = Read();
        Assert.Contains("The newest 200 of 205 entries.", page);
        Assert.Contains("<strong>205</strong>", page);
        Assert.Equal(200, Regex.Count(page, "<li class=\"ran\">"));
        Assert.DoesNotContain("SELECT 4 AS", page);
        Assert.Contains("Shortened here.", page);
        Assert.DoesNotContain(new string('x', 1000), page);
    }

    [Theory]
    [InlineData("table 'dbo.Payroll' is restricted", "off limits")]
    [InlineData("column 'x' is restricted (it comes from dbo.a.x)", "column that is off limits")]
    [InlineData("masked column dbo.a.b cannot be used in WHERE", "protected column")]
    [InlineData("function 'x' is not allowed", "allowed list")]
    [InlineData("unknown column 'table 'x' is restricted'", "not written in a way")]
    [InlineData("something new", "could not confirm")]
    public void Reasons_are_put_in_plain_words(string reason, string expected) =>
        Assert.Contains(expected, DashboardPage.Plain(false, reason));

    [Theory]
    [InlineData("docent-audit.jsonl")]
    [InlineData("docent-audit.jsonl.head")]
    [InlineData("docent.yaml")]
    [InlineData("notes.txt")]
    public async Task Other_files_are_never_overwritten(string name)
    {
        Config();
        await Log("SELECT 1");
        File.WriteAllText(_dir.File("notes.txt"), "keep me");
        var before = File.ReadAllText(_dir.File(name));
        Assert.Equal(Cli.Error, await RunAsync("--out", _dir.File(name)));
        Assert.Equal(before, File.ReadAllText(_dir.File(name)));
    }

    [Fact]
    public async Task The_page_is_as_private_as_the_audit_log_and_leaves_no_temp_file()
    {
        Config();
        await Log("SELECT 1");
        await RunAsync();
        await RunAsync();
        Assert.Empty(Directory.GetFiles(_dir.Path, "*.tmp"));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Page));
    }

    [Fact]
    public async Task Watch_rewrites_the_page_and_stops_claiming_to_be_live()
    {
        var config = Config();
        await Log("SELECT 1");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var run = RunAsync(stop.Token, "dashboard", "--config", config, "--watch");

        await UntilAsync(() => File.Exists(Page) && Read().Contains("SELECT 1"));
        Assert.Contains("<meta http-equiv=\"refresh\" content=\"3\">", Read());
        await Log("SELECT 2");
        await UntilAsync(() => Read().Contains("SELECT 2"));

        await stop.CancelAsync();
        Assert.Equal(Cli.Ok, await run);
        Assert.DoesNotContain("http-equiv=\"refresh\"", Read());
        Assert.Contains("Not updating.", Read());

        static async Task UntilAsync(Func<bool> done)
        {
            var deadline = Environment.TickCount64 + 15_000;
            while (!done())
            {
                Assert.True(Environment.TickCount64 < deadline, "the page was not updated");
                await Task.Delay(100);
            }
        }
    }
}
