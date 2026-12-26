using Docent.Core;
using Docent.Server;

namespace Docent.Server.Tests;

public class CliTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly StringWriter _out = new();
    private readonly StringWriter _err = new();
    public void Dispose() => _dir.Dispose();

    private static Components Fakes(bool safe = true, IResultMasker? masker = null) => new(
        new FakeGate(), masker ?? new FakeMasker(),
        (_, _) => new FakePreflight(safe),
        (_, _) => Task.FromResult(new LoadedCatalog(FakeCatalog.Sample(), [(new("dbo", "Encrypted"), "its definition is encrypted")])),
        _ => new FakeRunner(),
        (database, login, schemas, policy) =>
            $"-- fake script for {database} {login} {string.Join('+', schemas)} deny {string.Join('+', policy.DenyTables)}",
        ["india", "uae"]);

    private Task<int> RunAsync(Components components, string input, params string[] args) => Cli.RunAsync(
        args, components,
        new CliContext(new StringReader(input), _out, _err, name => name == "DOCENT_CONNECTION" ? "Server=fake" : null),
        default);

    private string Config(string yaml = "{}")
    {
        var path = _dir.File("docent.yaml");
        File.WriteAllText(path, yaml);
        return path;
    }

    [Theory]
    [InlineData("y\n", "allow_nolock: true")]
    [InlineData("n\n", "allow_nolock: false")]
    [InlineData("", "allow_nolock: false")]
    public async Task Init_asks_about_nolock_and_writes_a_config_that_loads(string answer, string expected)
    {
        Assert.Equal(0, await RunAsync(Fakes(), answer, "init", "--dir", _dir.Path, "--database", "Erp"));
        Assert.Contains("dirty read", _out.ToString());
        Assert.Contains(expected, File.ReadAllText(_dir.File("docent.yaml")));
        ConfigLoader.Load(_dir.File("docent.yaml"), ["india", "uae"]);
        DataDictionary.Load(_dir.File("docent-dictionary.yaml"));
        Assert.Contains("fake script for Erp docent_reader dbo", File.ReadAllText(_dir.File("docent-login.sql")));
    }

    [Fact]
    public async Task Init_keeps_existing_files()
    {
        Config("max_rows: 3");
        await RunAsync(Fakes(), "y\n", "init", "--dir", _dir.Path);
        Assert.Equal("max_rows: 3", File.ReadAllText(_dir.File("docent.yaml")));
    }

    [Fact]
    public async Task Init_writes_the_script_for_the_deny_lists_in_an_existing_config()
    {
        Config("deny_tables: [dbo.Payroll]");
        Assert.Equal(0, await RunAsync(Fakes(), "", "init", "--dir", _dir.Path));
        Assert.Contains("deny dbo.Payroll", File.ReadAllText(_dir.File("docent-login.sql")));

        Config("deny_tables: [dbo.Users]");
        await RunAsync(Fakes(), "", "init", "--dir", _dir.Path);
        Assert.Contains("deny dbo.Payroll", File.ReadAllText(_dir.File("docent-login.sql")));
        Assert.Contains("differs from the script below", _out.ToString());
    }

    [Fact]
    public async Task Serve_refuses_when_preflight_fails_and_writes_nothing_to_stdout()
    {
        Assert.Equal(Cli.Unsafe, await RunAsync(Fakes(safe: false), "", "serve", "--config", Config()));
        Assert.Equal("", _out.ToString());
        Assert.Contains("refusing to start", _err.ToString());
    }

    [Fact]
    public async Task Serve_refuses_a_tampered_audit_log()
    {
        File.WriteAllText(_dir.File("docent-audit.jsonl"), "junk\n");
        Assert.Equal(Cli.Error, await RunAsync(Fakes(), "", "serve", "--config", Config()));
        Assert.Equal("", _out.ToString());
        Assert.Contains("audit log", _err.ToString());
    }

    [Theory]
    [InlineData("serve")]
    [InlineData("serve", "--confg", "x")]
    [InlineData("nonsense")]
    public async Task Bad_arguments_fail_without_stdout(params string[] args)
    {
        Assert.Equal(Cli.Error, await RunAsync(Fakes(), "", args));
        Assert.Equal("", _out.ToString());
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 2)]
    public async Task Check_prints_the_permission_report(bool safe, int exit)
    {
        Assert.Equal(exit, await RunAsync(Fakes(safe), "", "check", "--config", Config()));
        Assert.Contains("fake: ", _out.ToString());
        Assert.Contains("dbo.Encrypted: its definition is encrypted", _out.ToString());
    }

    [Fact]
    public async Task Verify_audit_exit_code_follows_the_result()
    {
        var path = _dir.File("a.jsonl");
        Assert.Equal(Cli.Error, await RunAsync(Fakes(), "", "verify-audit", path));
        await new AuditLog(path).AppendAsync(new(DateTimeOffset.UtcNow, "c", "s", true, null, [], 0, 0), default);
        Assert.Equal(Cli.Ok, await RunAsync(Fakes(), "", "verify-audit", path));
        File.AppendAllText(path, "junk\n");
        Assert.Equal(Cli.Error, await RunAsync(Fakes(), "", "verify-audit", path));
    }

    private sealed class ScrubbingMasker : IResultMasker
    {
        public QueryResult Mask(QueryResult result, IReadOnlyList<MaskedOutput> masked, Policy policy) =>
            result with { Rows = [new object?[] { "***" }] };
    }

    [Fact]
    public async Task Report_holds_the_proof_pack()
    {
        var file = _dir.File("report.md");
        var exit = await RunAsync(Fakes(masker: new ScrubbingMasker()), "", "report", "--config",
            Config("deny_tables: [dbo.Payroll]"), "--out", file);
        Assert.Equal(Cli.Ok, exit);
        var text = File.ReadAllText(file);
        foreach (var part in new[] { "Database permissions", "Policy hash", "Masking self-test", "Where data goes", "Audit log", "all checks passed" })
            Assert.Contains(part, text);
        Assert.DoesNotContain("Server=fake", text);
    }

    [Fact]
    public async Task Report_fails_when_the_masker_lets_values_through()
    {
        // FakeMasker does no pattern scan.
        Assert.Equal(Cli.Unsafe, await RunAsync(Fakes(), "", "report", "--config", Config()));
        Assert.Contains("| india: PAN alone in a cell | FAIL |", _out.ToString());
        Assert.Contains("| Value in a masked column | PASS |", _out.ToString());
    }

    [Fact]
    public void Policy_hash_ignores_order_and_case_but_not_meaning()
    {
        var a = new Policy { DenyTables = [new("dbo", "A"), new("dbo", "B")] };
        var b = new Policy { DenyTables = [new("DBO", "b"), new("dbo", "a")] };
        Assert.Equal(ProofReport.PolicyHash(a), ProofReport.PolicyHash(b));
        Assert.NotEqual(ProofReport.PolicyHash(a), ProofReport.PolicyHash(a with { AllowGroupByMasked = true }));
    }

    [Fact]
    public void Policy_hash_covers_the_index_order_switch() => Assert.NotEqual(
        ProofReport.PolicyHash(new Policy()), ProofReport.PolicyHash(new Policy { AllowIndexOrderLeak = true }));

    [Theory]
    [InlineData("{}", false)]
    [InlineData("allow_index_order_leak: true", true)]
    public async Task Report_shows_whether_row_order_protection_is_weakened(string yaml, bool weakened)
    {
        await RunAsync(Fakes(), "", "report", "--config", Config(yaml));
        var text = _out.ToString();
        Assert.Equal(weakened, text.Contains("**WEAKENED PROTECTION: `allow_index_order_leak: true`.**"));
        Assert.Equal(!weakened, text.Contains("Row-order protection: on."));
    }

    [Theory]
    [InlineData("mask_columns: [dbo.Customer.Phone]", false)]
    [InlineData("mask_columns: [dbo.Customer.Phone]\nallow_index_order_leak: true", true)]
    public async Task Check_names_tables_sorted_by_a_protected_column(string yaml, bool weakened)
    {
        var customer = FakeCatalog.Table("Customer", "Id", "Phone") with
        {
            IndexKeys = [new(FakeCatalog.T("Customer"), "Phone")],
        };
        var components = Fakes() with
        {
            LoadCatalog = (_, _) => Task.FromResult(new LoadedCatalog(new FakeCatalog(customer), [])),
        };
        Assert.Equal(Cli.Ok, await RunAsync(components, "", "check", "--config", Config(yaml)));
        var text = _out.ToString();
        Assert.Contains("  - dbo.Customer: dbo.Customer.Phone", text);
        Assert.Equal(weakened, text.Contains("WEAKENED PROTECTION"));
        Assert.Equal(!weakened, text.Contains("Queries are refused on these"));
    }

    [Fact]
    public async Task Report_describes_local_and_ssh_use_and_prompt_injection()
    {
        await RunAsync(Fakes(), "", "report", "--config", Config());
        var text = _out.ToString();
        Assert.DoesNotContain("on this machine", text);
        Assert.Contains("runs `ssh` and Docent starts on a server", text);
        Assert.Contains("**Prompt injection:**", text);
        Assert.Contains("It cannot enforce that.", text);
    }

    [Fact]
    public void Third_party_notices_list_every_package_the_server_ships()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "Docent.slnx"))) root = root.Parent!;
        var notices = File.ReadAllText(Path.Combine(root.FullName, "deploy", "THIRD-PARTY-NOTICES.txt"));
        using var assets = System.Text.Json.JsonDocument.Parse(
            File.ReadAllText(Path.Combine(root.FullName, "src", "Docent.Server", "obj", "project.assets.json")));
        var packages = assets.RootElement.GetProperty("libraries").EnumerateObject()
            .Where(l => l.Value.GetProperty("type").GetString() == "package")
            .Select(l => l.Name.Replace('/', ' '))
            // Build tools the SDK can add; nothing of theirs is in the program.
            .Where(n => !n.StartsWith("Microsoft.NET.ILLink", StringComparison.Ordinal))
            .ToList();
        Assert.NotEmpty(packages);
        Assert.All(packages, p => Assert.Contains($"\n{p}: ", notices.Replace("\r\n", "\n")));
    }

    [Fact]
    public void Default_policy_hash_is_the_one_0_3_1_reports_show()
    {
        Assert.Equal("93958aaec70884350e304b43557bbf2e5abc68b7300e95ce579787a2f016064e",
            ProofReport.PolicyHash(new Policy()));
    }
}
