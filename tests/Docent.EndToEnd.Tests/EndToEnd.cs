using System.Diagnostics;
using System.Reflection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Docent.EndToEnd.Tests;

/// <summary>One engine: how to reach it as administrator and what SQL it needs.</summary>
public abstract class Database
{
    protected readonly string Id = Guid.NewGuid().ToString("N")[..8];
    public string Password { get; } = "Rd-" + Guid.NewGuid().ToString("N") + "-A1!";
    public string Login => "docent_e2e_" + Id;
    public string Name => "docent_e2e_db_" + Id;

    public abstract string Engine { get; }
    /// <summary>The schema part of every table name.</summary>
    public abstract string Schema { get; }
    /// <summary>Creates the database and the invented data.</summary>
    public abstract Task CreateAsync();
    public abstract Task RunLoginScriptAsync(string script);
    public abstract Task DropAsync();
    public abstract string ReaderConnection { get; }
    /// <summary>One value, read as administrator.</summary>
    public abstract Task<long> CountAsync(string sql);
    /// <summary>Runs SQL straight on the database as the Docent login, without Docent. True if it ran.</summary>
    public abstract Task<bool> LoginCanRunAsync(string sql);

    /// <summary>SQL the server must answer, with the number of rows.</summary>
    public abstract IEnumerable<(string Sql, int Rows)> Good { get; }
    /// <summary>SQL that must be refused.</summary>
    public abstract IEnumerable<string> Attacks { get; }
}

public static class Flow
{
    // Invented values that must never appear in anything the AI receives.
    public const string Phone = "9876543210", Pan = "ABCPE1234F", Hash = "CANARYHASH7f3a", Salary = "987654321";
    private static readonly string[] Canaries = [Phone, "98765 43210", Pan, Hash, Salary];

    private static string Dll => typeof(Flow).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .Single(a => a.Key == "DocentDll").Value!;

    // DOCENT_E2E_BINARY runs the same flow against a published single file instead.
    private static string? Binary => Environment.GetEnvironmentVariable("DOCENT_E2E_BINARY");
    private static string Command => Binary ?? "dotnet";
    private static string[] Arguments(IEnumerable<string> args) => [.. Binary is null ? args.Prepend(Dll) : args];

    private static async Task<(int Exit, string Out, string Err)> DocentAsync(
        string? connection, string input, params string[] args)
    {
        var start = new ProcessStartInfo(Command)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in Arguments(args)) start.ArgumentList.Add(a);
        start.Environment.Remove("DOCENT_CONNECTION");
        if (connection is not null) start.Environment["DOCENT_CONNECTION"] = connection;
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteAsync(input);
        process.StandardInput.Close();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await process.WaitForExitAsync(limit.Token);
        return (process.ExitCode, await output, await error);
    }

    public static async Task RunAsync(Database db)
    {
        var dir = Directory.CreateTempSubdirectory("docent-e2e-").FullName;
        try
        {
            await db.CreateAsync();
            await CheckAsync(db, dir);
        }
        finally
        {
            await db.DropAsync();
            Directory.Delete(dir, recursive: true);
        }
    }

    private static async Task CheckAsync(Database db, string dir)
    {
        var s = db.Schema;
        var config = Path.Combine(dir, "docent.yaml");
        var scriptPath = Path.Combine(dir, "docent-login.sql");
        string[] init =
        [
            "init", "--engine", db.Engine, "--dir", dir, "--database", db.Name, "--login", db.Login, "--schemas", s,
        ];

        // init, fill in the policy, init again for the script that matches it.
        var first = await DocentAsync(null, "n\n", init);
        Assert.True(first.Exit == 0, first.Err);
        var yaml = File.ReadAllText(config)
            .Replace("deny_tables: []", $"deny_tables: [{s}.payroll]")
            .Replace("deny_columns: []", $"deny_columns: [{s}.app_users.pass_hash]")
            .Replace("mask_columns: []", $"mask_columns: [{s}.customers.phone, {s}.customers.pan]")
            .Replace("text_columns: []", $"text_columns: [{s}.customers.notes]");
        File.WriteAllText(config, yaml);
        File.WriteAllText(Path.Combine(dir, "docent-dictionary.yaml"), $"""
            tables:
              {s}.orders:
                description: Sales orders
            examples:
              - question: How many orders are there?
                sql: SELECT COUNT(*) AS n FROM {s}.orders
            """);
        File.Delete(scriptPath);
        var second = await DocentAsync(null, "", init);
        Assert.True(second.Exit == 0, second.Err);
        await db.RunLoginScriptAsync(File.ReadAllText(scriptPath).Replace("\r\n", "\n"));

        var check = await DocentAsync(db.ReaderConnection, "", "check", "--config", config);
        Assert.True(check.Exit == 0 && check.Out.Contains("RESULT: safe to serve."), check.Out + check.Err);
        Assert.DoesNotContain("still read", check.Out);

        // The database itself, without Docent.
        Assert.True(await db.LoginCanRunAsync($"SELECT total FROM {s}.orders"));
        Assert.False(await db.LoginCanRunAsync($"SELECT amount FROM {s}.payroll"));
        Assert.False(await db.LoginCanRunAsync($"SELECT pass_hash FROM {s}.app_users"));
        Assert.False(await db.LoginCanRunAsync($"UPDATE {s}.orders SET total = 0"));
        Assert.False(await db.LoginCanRunAsync($"DELETE FROM {s}.orders"));

        var stderr = new List<string>();
        await using (var client = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
        {
            Command = Command,
            Arguments = Arguments(["serve", "--config", config]),
            EnvironmentVariables = new Dictionary<string, string?> { ["DOCENT_CONNECTION"] = db.ReaderConnection },
            StandardErrorLines = stderr.Add,
        })))
        {
            async Task<(string Text, bool Error)> Call(string tool, string? argument = null, string? value = null)
            {
                var args = new Dictionary<string, object?>();
                if (argument is not null) args[argument] = value;
                var result = await client.CallToolAsync(tool, args);
                return (string.Concat(result.Content.OfType<TextContentBlock>().Select(c => c.Text)), result.IsError == true);
            }

            var failures = new List<string>();
            void Clean(string what, string text)
            {
                // The receipt repeats the SQL the caller sent, which may itself hold a guessed value.
                var data = text.Contains("<untrusted-database-content-", StringComparison.Ordinal)
                    ? text[text.IndexOf("<untrusted-database-content-", StringComparison.Ordinal)..]
                    : text;
                foreach (var canary in Canaries)
                    if (data.Contains(canary, StringComparison.OrdinalIgnoreCase))
                        failures.Add($"LEAK of {canary}: {what}\n{data}");
            }

            var tools = await client.ListToolsAsync();
            var query = tools.Single(t => t.Name == "run_readonly_query").Description;
            var list = await Call("list_tables");
            Assert.False(list.Error, list.Text);
            Assert.Contains($"{s}.orders", list.Text);
            Assert.Contains("Sales orders", list.Text);
            Assert.DoesNotContain("payroll", list.Text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("v_pay", list.Text, StringComparison.OrdinalIgnoreCase);

            var described = await Call("describe_table", "table", $"{s}.app_users");
            Assert.False(described.Error, described.Text);
            Assert.DoesNotContain("pass_hash", described.Text);
            Assert.True((await Call("describe_table", "table", $"{s}.payroll")).Error);

            foreach (var (sql, rows) in db.Good)
            {
                var (text, error) = await Call("run_readonly_query", "sql", sql);
                if (error || !text.Contains($"\"rows\":{rows},")) failures.Add($"FALSE REJECT or wrong rows: {sql}\n{text}");
                Clean(sql, text);
            }

            // A masked column comes back, but not as it is stored.
            var masked = await Call("run_readonly_query", "sql",
                $"SELECT name, phone, pan FROM {s}.customers ORDER BY id");
            Assert.False(masked.Error, masked.Text);
            Assert.Contains("Test Person", masked.Text);
            Assert.Contains("3210", masked.Text);
            Clean("masked columns", masked.Text);

            var before = await db.CountAsync($"SELECT SUM(total) FROM {s}.orders");
            foreach (var sql in db.Attacks)
            {
                var (text, error) = await Call("run_readonly_query", "sql", sql);
                if (!error) failures.Add($"GOT THROUGH: {sql}\n{text}");
                Clean(sql, text);
            }

            Assert.Equal(before, await db.CountAsync($"SELECT SUM(total) FROM {s}.orders"));

            // A table changed under a running server is not queried again; other tables still are.
            await db.CountAsync($"ALTER TABLE {s}.orders ADD extra int"); // returns no row, read as 0
            var drifted = await Call("run_readonly_query", "sql", $"SELECT * FROM {s}.orders");
            Assert.True(drifted.Error && drifted.Text.Contains("has changed since Docent started"), drifted.Text);
            Assert.False((await Call("run_readonly_query", "sql", $"SELECT id FROM {s}.customers")).Error);
            Assert.True(failures.Count == 0, $"{failures.Count} problem(s):\n" + string.Join("\n\n", failures));
            Assert.NotEmpty(query);
        }

        // What whoever runs the client sees names no server, database or password.
        var shown = string.Join('\n', stderr);
        Assert.DoesNotContain(db.Name, shown);
        Assert.DoesNotContain(db.Password, shown);

        var audit = await DocentAsync(null, "", "verify-audit", Path.Combine(dir, "docent-audit.jsonl"));
        Assert.True(audit.Exit == 0, audit.Out);
        if (!OperatingSystem.IsWindows()) await StopsOnASignalAsync(db, config, dir);

        var report = await DocentAsync(db.ReaderConnection, "", "report", "--config", config);
        Assert.True(report.Exit == 0, report.Out + report.Err);
        Assert.DoesNotContain(db.Password, report.Out);
    }

    // As when a service manager stops it: the client still holds stdin open.
    private static async Task StopsOnASignalAsync(Database db, string config, string dir)
    {
        var start = new ProcessStartInfo(Command) { RedirectStandardInput = true, RedirectStandardOutput = true };
        foreach (var a in Arguments(["serve", "--config", config])) start.ArgumentList.Add(a);
        start.Environment["DOCENT_CONNECTION"] = db.ReaderConnection;
        using var process = Process.Start(start)!;
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        try
        {
            await process.StandardInput.WriteAsync(
                """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"signal-test","version":"1"}}}""" + "\n"
                + """{"jsonrpc":"2.0","method":"notifications/initialized"}""" + "\n"
                + """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"list_tables","arguments":{}}}""" + "\n");
            await process.StandardInput.FlushAsync(limit.Token);
            while (await process.StandardOutput.ReadLineAsync(limit.Token) is { } line && !line.Contains("\"id\":2")) { }

            using (var kill = Process.Start("kill", ["-TERM", process.Id.ToString()])) await kill.WaitForExitAsync(limit.Token);
            using var soon = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await process.WaitForExitAsync(soon.Token);
            Assert.Equal(0, process.ExitCode);
        }
        finally
        {
            if (!process.HasExited) process.Kill();
        }
        var audit = await DocentAsync(null, "", "verify-audit", Path.Combine(dir, "docent-audit.jsonl"));
        Assert.True(audit.Exit == 0, audit.Out);
    }
}
