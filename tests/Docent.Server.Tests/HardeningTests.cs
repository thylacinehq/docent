using System.Data.Common;
using Docent.Core;
using Docent.Server;

namespace Docent.Server.Tests;

public class TextColumnTests : IDisposable
{
    private readonly TempDir _dir = new();
    public void Dispose() => _dir.Dispose();

    private static readonly ColumnName Name = new(FakeCatalog.T("Customer"), "Name");

    private static DocentConfig Parse(string yaml) => ConfigLoader.Parse(yaml, "/tmp", ["india"]);

    [Fact]
    public void Config_key_maps_to_the_policy()
    {
        var policy = Parse("text_columns: [dbo.Customer.Name]").Policy;
        Assert.Equal([Name], policy.TextColumns);
    }

    [Theory]
    [InlineData("dbo.Customer.Nmae")]
    [InlineData("dbo.Custmer.Name")]
    public void An_entry_the_database_does_not_have_stops_startup(string entry)
    {
        var policy = Parse($"text_columns: [{entry}]").Policy;
        var ex = Assert.Throws<ConfigException>(() =>
            ConfigLoader.CheckAgainstCatalog(policy, new LoadedCatalog(FakeCatalog.Sample(), [])));
        Assert.Contains("text_columns", ex.Message);
    }

    [Fact]
    public async Task Describe_flags_free_text_columns_and_the_query_description_explains_them()
    {
        var policy = new Policy { TextColumns = [Name] };
        await using var h = await Harness.StartAsync(policy);
        var (text, _) = await h.CallAsync("describe_table", ("table", "dbo.Customer"));
        Assert.Contains("\"column\":\"Name\",\"masked\":false,\"free_text\":true", text);
        Assert.Contains("\"column\":\"Phone\",\"masked\":false,\"free_text\":false", text);
        Assert.Contains("free text", DocentTools.QueryDescription(policy));
        Assert.DoesNotContain("free text", DocentTools.QueryDescription(new Policy()));
    }

    [Fact]
    public void Policy_hash_covers_text_columns() =>
        Assert.NotEqual(ProofReport.PolicyHash(new Policy()), ProofReport.PolicyHash(new Policy { TextColumns = [Name] }));

    [Theory]
    [InlineData("check")]
    [InlineData("report")]
    public async Task Check_and_report_list_text_columns(string command)
    {
        var (_, output, _) = await CliRun.RunAsync(_dir, CliRun.Fakes(), "text_columns: [dbo.Customer.Name]", command);
        Assert.Contains("Free-text columns", output);
        Assert.Contains("dbo.Customer.Name", output);
    }
}

public class CliFailureTests : IDisposable
{
    private readonly TempDir _dir = new();
    public void Dispose() => _dir.Dispose();

    private sealed class ServerError() : DbException("Login failed for user 'erp_reader' on SECRET-HOST.");

    private static Components Unreachable(bool safe) =>
        CliRun.Fakes(safe) with { LoadCatalog = (_, _) => throw new ServerError() };

    [Fact]
    public async Task Check_still_gives_a_result_and_hides_the_server_message_when_the_database_cannot_be_read()
    {
        var (exit, output, error) = await CliRun.RunAsync(_dir, Unreachable(safe: false), "{}", "check");
        Assert.Equal(Cli.Unsafe, exit);
        Assert.Contains("RESULT: NOT safe", output);
        Assert.DoesNotContain("SECRET-HOST", output + error);
        Assert.DoesNotContain("erp_reader", output + error);
    }

    [Fact]
    public async Task Serve_hides_database_server_messages()
    {
        var (exit, output, error) = await CliRun.RunAsync(_dir, Unreachable(safe: true), "{}", "serve");
        Assert.Equal(Cli.Error, exit);
        Assert.Equal("", output);
        Assert.Contains("ServerError", error);
        Assert.DoesNotContain("SECRET-HOST", error);
    }

    [Theory]
    [InlineData(false, "deny_tables: []", "fake: login can write")]
    [InlineData(true, "deny_tables: [dbo.SecretPayroll]", "SecretPayroll")]
    public async Task Serve_keeps_the_detail_from_stderr_and_logs_it_beside_the_audit_log(bool safe, string yaml, string detail)
    {
        var (exit, output, error) = await CliRun.RunAsync(_dir, CliRun.Fakes(safe), yaml, "serve");

        Assert.NotEqual(Cli.Ok, exit);
        Assert.Equal("", output);
        Assert.DoesNotContain(detail, error);
        Assert.DoesNotContain(_dir.Path, error);
        var log = _dir.File("docent-serve.log");
        Assert.Contains(detail, File.ReadAllText(log));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(log));
    }

    [Theory]
    [InlineData("--login")]
    [InlineData("--database")]
    [InlineData("--dir")]
    public async Task Init_rejects_an_empty_value(string option)
    {
        var error = new StringWriter();
        var exit = await Cli.RunAsync(["init", option, ""], CliRun.Fakes(),
            new CliContext(new StringReader(""), new StringWriter(), error, _ => null), default);
        Assert.Equal(Cli.Error, exit);
        Assert.Contains(option, error.ToString());
        Assert.DoesNotContain("connection string", error.ToString());
    }

    [Fact]
    public void A_path_with_a_nul_character_is_a_config_error() =>
        Assert.Throws<ConfigException>(() => ConfigLoader.Parse("audit_file: \"a\\0b\"", "/tmp", []));
}

public class UnrecordedCallTests
{
    [Theory]
    [InlineData("run_readonly_query", "sql", null)]
    [InlineData("run_readonly_query", "sql", 5)]
    [InlineData("run_readonly_query", "query", "SELECT 1")]
    [InlineData("describe_table", "name", "dbo.Customer")]
    public async Task A_call_with_a_missing_or_wrong_argument_is_audited(string tool, string key, object? value)
    {
        await using var h = await Harness.StartAsync();
        var (text, error) = await h.CallAsync(tool, (key, value));
        Assert.True(error);
        Assert.StartsWith("Rejected: ", text);
        var entry = Assert.Single(h.Audit.Entries);
        Assert.False(entry.Allowed);
        Assert.Contains(tool, entry.Sql);
        Assert.Equal(0, h.Runner.Calls);
    }
}

public class MissingHeadTests : IDisposable
{
    private readonly TempDir _dir = new();
    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task Appending_refuses_when_the_head_record_was_removed()
    {
        var path = _dir.File("a.jsonl");
        var log = new AuditLog(path);
        var entry = new AuditEntry(DateTimeOffset.UtcNow, "c", "s", true, null, [], 0, 0);
        for (var i = 0; i < 3; i++) await log.AppendAsync(entry, default);

        // Cutting the last line and the head together must not be healed by the next write.
        File.WriteAllText(path, string.Concat(File.ReadAllLines(path).Take(2).Select(l => l + "\n")));
        File.Delete(path + ".head");

        await Assert.ThrowsAsync<AuditException>(() => log.AppendAsync(entry, default));
        Assert.False((await AuditLog.VerifyAsync(path, default)).Ok);
    }
}

internal static class CliRun
{
    public static Components Fakes(bool safe = true) => new(
        new FakeGate(), new FakeMasker(),
        (_, _) => new FakePreflight(safe),
        (_, _) => Task.FromResult(new LoadedCatalog(FakeCatalog.Sample(), [])),
        _ => new FakeRunner(),
        (_, _, _, _) => "-- script",
        ["india"]);

    public static async Task<(int Exit, string Output, string Error)> RunAsync(
        TempDir dir, Components components, string yaml, string command)
    {
        var config = dir.File("docent.yaml");
        File.WriteAllText(config, yaml);
        StringWriter output = new(), error = new();
        var exit = await Cli.RunAsync([command, "--config", config], components,
            new CliContext(new StringReader(""), output, error, _ => "Server=fake"), default);
        return (exit, output.ToString(), error.ToString());
    }
}
