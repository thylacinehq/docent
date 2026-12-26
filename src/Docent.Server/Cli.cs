using System.Data.Common;
using System.Text;
using Docent.Core;
using ModelContextProtocol.Server;

namespace Docent.Server;

public sealed record CliContext(
    TextReader Input,
    TextWriter Output,
    TextWriter Error,
    Func<string, string?> Env);

public static class Cli
{
    public const int Ok = 0, Error = 1, Unsafe = 2;

    private const string Usage = """
        docent init [--engine sqlserver|postgres|mysql] [--dir <folder>] [--database <name>] [--login <name>] [--schemas dbo,sales]
        docent check --config <docent.yaml>
        docent serve --config <docent.yaml>
        docent report --config <docent.yaml> [--out <file.md>]
        docent dashboard --config <docent.yaml> [--out <file.html>] [--watch]
        docent verify-audit <audit.jsonl>
        docent repair-audit <audit.jsonl>
        """;

    /// <summary>In serve mode nothing goes to <c>Output</c>: stdout belongs to the protocol.</summary>
    public static Task<int> RunAsync(string[] args, Components components, CliContext io, CancellationToken ct) =>
        RunAsync(args, _ => components, io, ct);

    /// <summary>The config picks the engine, and with it the gate and database parts.</summary>
    public static async Task<int> RunAsync(
        string[] args, Func<Engine, Components> engines, CliContext io, CancellationToken ct)
    {
        try
        {
            switch (args)
            {
                case ["serve", .. var rest]:
                    return await ServeAsync(Options(rest, "--config"), engines, io, ct);
                case ["check", .. var rest]:
                    return await CheckAsync(Options(rest, "--config"), engines, io, ct);
                case ["report", .. var rest]:
                    return await ReportAsync(Options(rest, "--config", "--out"), engines, io, ct);
                case ["dashboard", .. var rest]:
                    var once = rest.Where(a => a != "--watch").ToArray();
                    return await Dashboard.RunAsync(
                        Options(once, "--config", "--out"), once.Length < rest.Length, engines(Engine.SqlServer), io, ct);
                case ["init", .. var rest]:
                    return Init(Options(rest, "--dir", "--database", "--login", "--schemas", "--engine"), engines, io);
                case ["repair-audit", var file]:
                    var repaired = await AuditLog.RepairAsync(file, $"{Environment.UserName} via docent repair-audit", ct);
                    io.Output.WriteLine(repaired.Message);
                    return repaired.Ok ? Ok : Error;
                case ["verify-audit", var file]:
                    var result = await AuditLog.VerifyAsync(file, ct);
                    io.Output.WriteLine(result.Message);
                    return result.Ok ? Ok : Error;
                case ["help" or "--help" or "-h"]:
                    io.Output.WriteLine(Usage);
                    return Ok;
                default:
                    io.Error.WriteLine(Usage);
                    return Error;
            }
        }
        catch (OperationCanceledException) { return Ok; }
        catch (Exception ex)
        {
            io.Error.WriteLine("docent: " + Explain(ex));
            return Error;
        }
    }

    private static string Explain(Exception ex) => ex switch
    {
        ConfigException or AuditException or QueryFailedException => ex.Message,
        DbException => DatabaseFailure(ex),
        // Connection-string parse errors can quote parts of the string, password included.
        ArgumentException or FormatException or KeyNotFoundException =>
            $"{ex.GetType().Name}. Check the connection string (not shown, it may hold a password).",
        _ => $"{ex.GetType().Name}: {ex.Message}",
    };

    /// <summary>Server messages can name logins, databases and hosts, so only the type is shown.</summary>
    private static string DatabaseFailure(Exception ex) =>
        $"Could not read the database ({ex.GetType().Name}). Its message is not shown; "
        + "`docent check` reports the error number.";

    private static Dictionary<string, string> Options(string[] args, params string[] allowed)
    {
        var result = new Dictionary<string, string>();
        for (var i = 0; i < args.Length; i += 2)
        {
            if (!allowed.Contains(args[i]) || i + 1 >= args.Length || !result.TryAdd(args[i], args[i + 1]))
                throw new ConfigException($"Bad argument '{args[i]}'.\n{Usage}");
            if (string.IsNullOrWhiteSpace(args[i + 1])) throw new ConfigException($"{args[i]} needs a value.");
        }
        return result;
    }

    private static (DocentConfig Config, Components Components, string Connection) Open(
        Dictionary<string, string> options, Func<Engine, Components> engines, CliContext io)
    {
        if (!options.TryGetValue("--config", out var path)) throw new ConfigException("--config <docent.yaml> is required.");
        // The masker's packs are the same for every engine.
        var config = ConfigLoader.Load(path, engines(Engine.SqlServer).PiiPacks);
        var connection = io.Env(config.ConnectionEnv);
        return string.IsNullOrWhiteSpace(connection)
            ? throw new ConfigException($"Environment variable {config.ConnectionEnv} is not set. It must hold the {Engines.Name(config.Engine)} connection string.")
            : (config, engines(config.Engine), connection);
    }

    private static async Task<int> ServeAsync(
        Dictionary<string, string> options, Func<Engine, Components> engines, CliContext io, CancellationToken ct)
    {
        var (config, components, connection) = Open(options, engines, io);
        // Stderr reaches whoever runs the client, over SSH someone who may not see the policy or the server.
        // The detail goes beside the audit log, which only the account running Docent can read.
        using var log = OperatorLog(config.AuditFile);
        var where = log == TextWriter.Null ? "run `docent check` as the operator" : $"see {ServeLog} beside the audit log";
        try
        {
            return await ServeAsync(config, components, connection, log, where, io, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.WriteLine("docent: " + Explain(ex));
            io.Error.WriteLine($"docent: could not start ({ex.GetType().Name}); {where}.");
            return Error;
        }
    }

    private const string ServeLog = "docent-serve.log";

    private static TextWriter OperatorLog(string auditFile)
    {
        try
        {
            var path = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(auditFile))!, ServeLog);
            var file = AuditLog.Open(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            return TextWriter.Synchronized(new StreamWriter(file) { AutoFlush = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or AuditException)
        {
            return TextWriter.Null;
        }
    }

    private static async Task<int> ServeAsync(
        DocentConfig config, Components components, string connection, TextWriter log, string where,
        CliContext io, CancellationToken ct)
    {
        var report = await components.Preflight(connection, config.Policy).CheckAsync(ct);
        if (!report.Safe)
        {
            log.WriteLine(report.Text);
            io.Error.WriteLine($"docent: refusing to start, preflight did not pass; {where}.");
            return Unsafe;
        }

        var loaded = await components.LoadCatalog(connection, ct);
        ConfigLoader.CheckAgainstCatalog(config.Policy, loaded);
        var catalog = loaded.Catalog;
        if (loaded.Excluded.Count > 0)
            log.WriteLine($"docent: {loaded.Excluded.Count} objects cannot be queried; `docent check` lists them.");

        var dictionary = config.DictionaryFile is { } f ? DataDictionary.Load(f) : DataDictionary.Empty;
        var view = new Visibility(config.Policy, catalog);
        foreach (var w in dictionary.Warnings(view))
            log.WriteLine("docent: dictionary: " + w);
        // Before serving, so a bad example stops the start instead of failing a call later.
        dictionary.Approve(components.Gate, config.Policy, catalog, view);

        var audit = new AuditLog(config.AuditFile);
        var state = await audit.OpenAndVerifyAsync(ct);
        if (!state.Ok) throw new AuditException($"refusing to start, audit log check failed. {state.Message} ({audit.FilePath})");

        var session = new Session(
            config.Policy, catalog, components.Gate, components.Runner(connection), components.Masker,
            audit, dictionary, log, config.Engine);
        log.WriteLine($"docent: serving {catalog.All.Count} objects, audit log {audit.FilePath}");
        io.Error.WriteLine("docent: serving");
        var docent = new DocentTools(session);
        var input = new RequestLines(Console.OpenStandardInput(), RequestLines.DefaultLimit,
            () => docent.RecordOversizedRequest(RequestLines.DefaultLimit));
        await McpHost.RunAsync(docent, session,
            new StreamServerTransport(input, new BufferedStream(Console.OpenStandardOutput()), "docent"), ct);
        return Ok;
    }

    private static async Task<int> CheckAsync(
        Dictionary<string, string> options, Func<Engine, Components> engines, CliContext io, CancellationToken ct)
    {
        var (config, components, connection) = Open(options, engines, io);
        var report = await components.Preflight(connection, config.Policy).CheckAsync(ct);
        io.Output.WriteLine(report.Text);
        LoadedCatalog loaded;
        try { loaded = await components.LoadCatalog(connection, ct); }
        catch (Exception ex) when (ex is not (ConfigException or OperationCanceledException))
        {
            io.Output.WriteLine(ex is DbException ? DatabaseFailure(ex) : $"Could not read the database ({ex.GetType().Name}).");
            io.Output.WriteLine("RESULT: NOT safe. `docent serve` will refuse to start.");
            return Unsafe;
        }
        ConfigLoader.CheckAgainstCatalog(config.Policy, loaded);
        if (config.Policy.TextColumns.Count > 0)
        {
            io.Output.WriteLine("Free-text columns (selectable as they are and pattern-scanned; no functions or filters):");
            foreach (var c in config.Policy.TextColumns) io.Output.WriteLine($"  - {c.Table}.{c.Column}");
        }
        var inherited = InheritedRules(config.Policy, loaded.Catalog);
        if (inherited.Count > 0)
        {
            io.Output.WriteLine("Computed columns that take a rule from what they read:");
            foreach (var line in inherited) io.Output.WriteLine("  - " + line);
        }
        var covered = config.Policy.CoveringComputed(loaded.Catalog);
        // Asked with the protection on, so the tables are still named when the config has turned it off.
        var protectedOrder = covered with { AllowIndexOrderLeak = false };
        var ordered = loaded.Catalog.All.Where(o => protectedOrder.OrderShowsProtected(o)).ToList();
        var allowed = config.Policy.AllowIndexOrderLeak;
        if (allowed)
        {
            io.Output.WriteLine("WEAKENED PROTECTION: allow_index_order_leak is true, so row order can show how hidden values rank.");
            if (config.Engine == Engine.Postgres)
                io.Output.WriteLine("Index scans are not turned off, so any index on a protected column can order rows.");
        }
        if (ordered.Count > 0)
        {
            if (allowed)
                io.Output.WriteLine("Queries run on these although an index (or cluster or partition key) is sorted by a protected column:");
            else
            {
                io.Output.WriteLine("Queries are refused on these, because an index (or cluster or partition key) is sorted by a");
                io.Output.WriteLine("protected column. Drop the index, or accept that row order shows how values rank");
                io.Output.WriteLine("(allow_index_order_leak: true):");
            }
            foreach (var o in ordered)
                io.Output.WriteLine($"  - {o.Name}: {string.Join(", ", o.IndexKeys.Distinct().Select(k => $"{k.Table}.{k.Column}"))}");
        }
        if (loaded.Excluded.Count > 0)
        {
            io.Output.WriteLine("Cannot be queried:");
            foreach (var (name, reason) in loaded.Excluded) io.Output.WriteLine($"  - {name}: {reason}");
        }
        if (config.DictionaryFile is { } f)
        {
            var dictionary = DataDictionary.Load(f);
            var view = new Visibility(config.Policy, loaded.Catalog);
            foreach (var w in dictionary.Warnings(view)) io.Output.WriteLine("Dictionary: " + w);
            var examples = dictionary.Approve(components.Gate, config.Policy, loaded.Catalog, view);
            io.Output.WriteLine($"Dictionary examples accepted by the gate: {examples.Count}");
        }
        io.Output.WriteLine(report.Safe ? "RESULT: safe to serve." : "RESULT: NOT safe. `docent serve` will refuse to start.");
        return report.Safe ? Ok : Unsafe;
    }

    private static List<string> InheritedRules(Policy policy, ICatalog catalog)
    {
        var covered = policy.CoveringComputed(catalog);
        return [.. covered.DenyColumns.Except(policy.DenyColumns).Select(c => $"{c.Table}.{c.Column}: denied")
            .Concat(covered.MaskColumns.Except(policy.MaskColumns).Select(c => $"{c.Table}.{c.Column}: masked"))
            .Concat(covered.TextColumns.Except(policy.TextColumns).Select(c => $"{c.Table}.{c.Column}: free text"))];
    }

    private static async Task<int> ReportAsync(
        Dictionary<string, string> options, Func<Engine, Components> engines, CliContext io, CancellationToken ct)
    {
        var (config, components, connection) = Open(options, engines, io);
        var (text, passed) = await ProofReport.BuildAsync(options["--config"], config, connection, components, ct);
        if (options.TryGetValue("--out", out var file))
        {
            File.WriteAllText(file, text, new UTF8Encoding(false));
            io.Output.WriteLine($"Report written to {Path.GetFullPath(file)}. " + (passed ? "All checks passed." : "Some checks FAILED."));
        }
        else io.Output.Write(text);
        return passed ? Ok : Unsafe;
    }

    private static int Init(Dictionary<string, string> options, Func<Engine, Components> engines, CliContext io)
    {
        var dir = Path.GetFullPath(options.GetValueOrDefault("--dir", "."));
        var asked = options.TryGetValue("--engine", out var name) ? Engines.Parse(name) : (Engine?)null;
        var database = options.GetValueOrDefault("--database", "YourDatabase");
        var login = options.GetValueOrDefault("--login", "docent_reader");
        var packs = engines(Engine.SqlServer).PiiPacks;
        Directory.CreateDirectory(dir);

        var configPath = Path.Combine(dir, "docent.yaml");
        if (File.Exists(configPath)) io.Output.WriteLine($"Kept existing {configPath}");
        else
        {
            var chosen = asked ?? Engine.SqlServer;
            Write(configPath, Templates.Config(chosen, chosen == Engine.SqlServer && AskNoLock(io)));
        }

        // The script denies what the config denies, so an existing config is read.
        var config = ConfigLoader.Load(configPath, packs);
        var (engine, policy) = (config.Engine, config.Policy);
        if (asked is { } wanted && wanted != engine)
            throw new ConfigException($"{configPath} is for engine {Engines.Key(engine)}, not {Engines.Key(wanted)}.");
        var schemas = options.GetValueOrDefault("--schemas", Engines.DefaultSchemas(engine, database))
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        // A line of its own inside a name could end a batch of the script early.
        var names = schemas.Append(database).Append(login)
            .Concat(policy.DenyTables.SelectMany(t => new[] { t.Schema, t.Name }))
            .Concat(policy.DenyColumns.SelectMany(c => new[] { c.Table.Schema, c.Table.Name, c.Column }));
        if (names.Any(n => n.Any(char.IsControl)))
            throw new ConfigException("A database, login, schema, table or column name holds a control character.");
        string script;
        try { script = engines(engine).LoginScript(database, login, schemas, policy); }
        // The script builders refuse names they cannot write safely.
        catch (ArgumentException ex) { throw new ConfigException(ex.Message); }
        foreach (var (file, content) in new[] { ("docent-dictionary.yaml", Templates.Dictionary(engine)), ("docent-login.sql", script) })
        {
            var path = Path.Combine(dir, file);
            if (!File.Exists(path)) Write(path, content);
            else if (file.EndsWith(".sql") && File.ReadAllText(path) != content)
                io.Output.WriteLine($"Kept existing {path}, which differs from the script below. "
                    + "Delete it and run init again to write the new one.");
            else io.Output.WriteLine($"Kept existing {path}");
        }
        io.Output.WriteLine();
        io.Output.WriteLine(script);
        return Ok;

        void Write(string path, string content)
        {
            File.WriteAllText(path, content, new UTF8Encoding(false));
            io.Output.WriteLine($"Wrote {path}");
        }
    }

    /// <summary>No answer means no.</summary>
    private static bool AskNoLock(CliContext io)
    {
        io.Output.WriteLine("Allow WITH (NOLOCK) in queries?");
        io.Output.WriteLine("  NOLOCK reads data that other transactions have not committed yet (a \"dirty read\").");
        io.Output.WriteLine("  Answers can include values that are later rolled back, and rows can be missed or counted twice.");
        io.Output.WriteLine("  Many ERP reports use it so that reading does not block people who are working.");
        io.Output.Write("Allow NOLOCK? [y/N] ");
        var answer = io.Input.ReadLine()?.Trim();
        io.Output.WriteLine();
        return string.Equals(answer, "y", StringComparison.OrdinalIgnoreCase)
            || string.Equals(answer, "yes", StringComparison.OrdinalIgnoreCase);
    }
}

internal static class Templates
{
    public static string Config(Engine engine, bool allowNoLock) => $"""
        # Docent configuration. Unknown keys and bad values stop Docent from starting.
        {EngineLine(engine)}connection_env: DOCENT_CONNECTION   # NAME of the variable holding the connection string
        audit_file: docent-audit.jsonl      # relative paths start at this file's folder
        dictionary: docent-dictionary.yaml

        # Names are schema.table and schema.table.column. Use [brackets] for names with spaces or dots.
        deny_tables: []      # e.g. [dbo.Payroll]
        deny_columns: []     # any reference is rejected, e.g. [dbo.Users.PasswordHash]
        mask_columns: []     # selectable, values come back masked, e.g. [dbo.Customer.Phone]
        text_columns: []     # free text that may hold IDs: selectable as is, no functions or filters, e.g. [dbo.Order.Remarks]

        {NoLockLines(engine, allowNoLock)}# Lets the AI group by a masked column. Reveals how often each value occurs.
        allow_group_by_masked: false

        max_rows: 500
        max_chars: 100000
        max_columns: 500             # a result with more columns is refused
        max_concurrent_queries: 8    # one more query is refused as busy
        timeout_ms: 15000
        lock_timeout_ms: 3000
        {CostLine(engine)}
        pii_packs: [india]   # india, uae

        """;

    // Each ends with a newline or nothing, so a line that does not apply leaves no gap.
    private static string EngineLine(Engine engine) =>
        engine == Engine.SqlServer ? "" : $"engine: {Engines.Key(engine)}\n";

    private static string NoLockLines(Engine engine, bool allow) => engine == Engine.SqlServer
        ? $"# NOLOCK reads uncommitted data (dirty reads): answers can be wrong.\nallow_nolock: {(allow ? "true" : "false")}\n"
        : "";

    private static string CostLine(Engine engine) => engine switch
    {
        Engine.MySql => "# MySQL has no estimated-cost limit: only timeout_ms stops an expensive query.",
        _ => $"query_cost_limit: {Engines.DefaultCostLimit(engine)}  # {Engines.Name(engine)}'s estimated cost; "
            + "dearer queries are not started. 0 = off",
    };

    public static string Dictionary(Engine engine) => engine == Engine.SqlServer
        ? SqlServerDictionary
        : SqlServerDictionary.Replace("dbo.", engine == Engine.Postgres ? "public." : "erp.")
            .Replace("CAST(GETDATE() AS date)", engine == Engine.Postgres ? "CURRENT_DATE" : "CURDATE()");

    private const string SqlServerDictionary = """
        # What cryptic names mean, shown to the AI. Do not put personal data or secrets here.
        # A description that names a denied table or column is not shown.
        #
        # tables:
        #   dbo.VBAK:
        #     description: Sales order header
        #     columns:
        #       ERDAT: Date the order was created
        # joins:
        #   - from: dbo.VBAP
        #     to: dbo.VBAK
        #     columns: { VBELN: VBELN }        # column of `from`: column of `to`
        #     note: Lines to their order
        # examples:                            # each must pass the gate, or Docent does not start
        #   - question: How many orders were created today?
        #     sql: SELECT COUNT(*) FROM dbo.VBAK WHERE ERDAT = CAST(GETDATE() AS date)
        tables: {}

        """;
}
