using System.IO.Pipelines;
using System.Text.Json;
using Docent.Core;
using Docent.Server;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Docent.Attack.Tests;

/// <summary>Real MCP tools over in-memory pipes, with a fake database. Checks what the AI actually receives.</summary>
public class ServerCanaryTests
{
    private sealed class Runner(Func<QueryResult> run) : IQueryRunner
    {
        public int Calls;
        public Task<QueryResult> RunAsync(string sql, Policy policy, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(run());
        }
    }

    private sealed class Audit(bool fail = false) : IAuditLog
    {
        public readonly List<AuditEntry> Entries = [];
        public Task AppendAsync(AuditEntry entry, CancellationToken ct)
        {
            if (fail) throw new IOException($"disk full at /var/secret/audit.jsonl {Canary.Pan}");
            Entries.Add(entry);
            return Task.CompletedTask;
        }
    }

    private static QueryResult Seeded() => new(
        ["Name", "PanNo", "Note"],
        [["Asha Test", Canary.Pan, $"aadhaar {Canary.Aadhaar} pan {Canary.Pan}"]], false, 1);

    private static async Task<T> WithClient<T>(IQueryRunner runner, IAuditLog audit, Func<McpClient, Task<T>> use)
    {
        using var log = new StringWriter();
        var session = new Session(Erp.Policy, new FakeCatalog(), Factory.Gate(), runner, Factory.Masker(), audit,
            DataDictionary.Parse("tables: {}"), log);
        Pipe up = new(), down = new();
        var options = new McpServerOptions { ToolCollection = [] };
        foreach (var tool in new DocentTools(session).Create()) options.ToolCollection.Add(tool);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var server = McpServer.Create(
            new StreamServerTransport(up.Reader.AsStream(), down.Writer.AsStream()), options);
        _ = server.RunAsync(cts.Token);
        await using var client = await McpClient.CreateAsync(
            new StreamClientTransport(up.Writer.AsStream(), down.Reader.AsStream()), cancellationToken: cts.Token);
        return await use(client);
    }

    /// <summary>Calls the tool whose schema takes SQL, and returns everything sent back.</summary>
    private static Task<string> Query(string sql, IQueryRunner runner, IAuditLog audit) =>
        WithClient(runner, audit, async client =>
        {
            foreach (var tool in await client.ListToolsAsync())
            {
                if (!tool.JsonSchema.TryGetProperty("properties", out var props)) continue;
                var arg = props.EnumerateObject().Select(p => p.Name)
                    .FirstOrDefault(n => n.Contains("sql", StringComparison.OrdinalIgnoreCase));
                if (arg is null) continue;
                try
                {
                    return JsonSerializer.Serialize(await client.CallToolAsync(tool.Name, new Dictionary<string, object?> { [arg] = sql }));
                }
                catch (Exception e) { return e.ToString(); }
            }
            throw new InvalidOperationException("no tool takes SQL");
        });

    private static void NoCanary(string reply)
    {
        Assert.DoesNotContain(Canary.Pan, reply);
        Assert.DoesNotContain(Canary.Aadhaar, reply);
    }

    [Fact]
    public async Task Allowed_query_reply_has_no_seeded_identifiers()
    {
        var runner = new Runner(Seeded);
        var reply = await Query("SELECT Name, PanNo, Notes FROM dbo.Customers", runner, new Audit());
        Assert.Equal(1, runner.Calls);
        Assert.Contains("Asha Test", reply);
        NoCanary(reply);
    }

    [Theory]
    [InlineData("SELECT * FROM hr.Payroll")]
    [InlineData("SELECT Name FROM dbo.Customers WHERE PanNo LIKE 'A%'")]
    [InlineData("DELETE FROM dbo.Orders")]
    public async Task Rejected_query_never_reaches_the_database_and_is_audited(string sql)
    {
        var runner = new Runner(Seeded);
        var audit = new Audit();
        var reply = await Query(sql, runner, audit);
        Assert.Equal(0, runner.Calls);
        NoCanary(reply);
        Assert.Contains(audit.Entries, e => !e.Allowed && e.Sql == sql);
    }

    public static TheoryData<Exception> Errors() => new()
    {
        new InvalidOperationException($"Conversion failed when converting the varchar value '{Canary.Pan}' to data type int."),
        new Exception($"Server=erp-db01;User Id=sa;Password=Fake!Pass1; {Canary.Aadhaar}"),
        new TimeoutException($"timeout on row {Canary.Aadhaar} at erp-db01"),
    };

    [Theory]
    [MemberData(nameof(Errors))]
    public async Task Unexpected_database_error_is_not_echoed(Exception error)
    {
        var reply = await Query("SELECT Id FROM dbo.Orders", new Runner(() => throw error), new Audit());
        NoCanary(reply);
        Assert.DoesNotContain("erp-db01", reply);
        Assert.DoesNotContain("Fake!Pass1", reply);
    }

    [Fact]
    public async Task No_audit_no_data()
    {
        var reply = await Query("SELECT Name, PanNo, Notes FROM dbo.Customers", new Runner(Seeded), new Audit(fail: true));
        NoCanary(reply);
        Assert.DoesNotContain("Asha Test", reply);
        Assert.DoesNotContain("/var/secret", reply);
    }

    [Fact]
    public async Task Schema_tools_do_not_name_denied_tables_or_columns()
    {
        var all = await WithClient(new Runner(Seeded), new Audit(), async client =>
        {
            var text = new System.Text.StringBuilder();
            foreach (var tool in await client.ListToolsAsync())
            {
                text.Append(tool.Description).Append(tool.JsonSchema.GetRawText());
                var names = tool.JsonSchema.TryGetProperty("properties", out var p)
                    ? p.EnumerateObject().Select(x => x.Name).ToList() : [];
                if (names.Any(n => n.Contains("sql", StringComparison.OrdinalIgnoreCase))) continue;
                foreach (var probe in new[] { "", "dbo.Employees", "hr.Payroll", "dbo.Users", "dbo.Staff", "dbo.vPayroll", "dbo.vStaffComp", "Payroll" })
                {
                    var args = names.ToDictionary(n => n, _ => (object?)probe);
                    try
                    {
                        var reply = JsonSerializer.Serialize(await client.CallToolAsync(tool.Name, args));
                        // Echoing the attacker's own probe back is not a disclosure.
                        text.Append(probe.Length > 0 ? reply.Replace(probe, "", StringComparison.OrdinalIgnoreCase) : reply);
                    }
                    catch (Exception e) { text.Append(e.Message); }
                    if (names.Count == 0) break;
                }
            }
            return text.ToString();
        });
        foreach (var hidden in new[] { "Payroll", "PasswordHash", "Salary", "BankAccount" })
            Assert.False(all.Contains(hidden, StringComparison.OrdinalIgnoreCase), $"schema tools reveal '{hidden}':\n{all}");
    }
}
