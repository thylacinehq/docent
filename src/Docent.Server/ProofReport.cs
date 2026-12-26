using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Docent.Core;

namespace Docent.Server;

/// <summary>The document handed to whoever approves connecting an AI to the database.</summary>
public static class ProofReport
{
    private const string Canary = "CANARY-7Q2X-MASKED-COLUMN";

    /// <summary>Invented values in the formats each pack sets out to recognise, plus email, which is always on.</summary>
    private static readonly Dictionary<string, (string Kind, string Value)[]> Samples = new()
    {
        ["india"] =
        [
            ("PAN", "ABCPE1234F"),
            ("Aadhaar", "2341 2341 2346"),
            ("GSTIN", "27ABCPE1234F1Z5"),
            ("Mobile number", "+91 98765 43210"),
            ("Email address", "asha.rao@example.com"),
        ],
        ["uae"] =
        [
            ("Emirates ID", "784-1987-1234567-6"),
            ("Email address", "noura@example.com"),
        ],
    };

    public static string PolicyHash(Policy policy)
    {
        static string[] Sorted(IEnumerable<string> items) =>
            [.. items.Select(i => i.ToLowerInvariant()).Distinct().Order(StringComparer.Ordinal)];
        static string Column(ColumnName c) => $"{c.Table}.{c.Column}";

        var canonical = JsonSerializer.SerializeToUtf8Bytes(new
        {
            deny_tables = Sorted(policy.DenyTables.Select(t => t.ToString())),
            deny_columns = Sorted(policy.DenyColumns.Select(Column)),
            mask_columns = Sorted(policy.MaskColumns.Select(Column)),
            text_columns = Sorted(policy.TextColumns.Select(Column)),
            allow_nolock = policy.AllowNoLock,
            allow_group_by_masked = policy.AllowGroupByMasked,
            // Written only when on, so a policy that keeps the protection hashes as it did before 0.3.2.
            allow_index_order_leak = policy.AllowIndexOrderLeak ? true : (bool?)null,
            max_rows = policy.MaxRows,
            max_chars = policy.MaxChars,
            max_columns = policy.MaxColumns,
            max_concurrent_queries = policy.MaxConcurrentQueries,
            timeout_ms = policy.TimeoutMs,
            lock_timeout_ms = policy.LockTimeoutMs,
            query_cost_limit = policy.QueryCostLimit,
            pii_packs = Sorted(policy.PiiPacks),
        }, new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull });
        return Convert.ToHexStringLower(SHA256.HashData(canonical));
    }

    public static IReadOnlyList<(string Check, bool Passed)> SelfTest(IResultMasker masker, Policy policy)
    {
        var results = new List<(string, bool)>();
        var column = new ColumnName(new TableName("selftest", "t"), "secret");

        // Compared on letters and digits only, so re-spaced output does not count as hidden.
        static string Strip(string v) => new([.. v.Where(char.IsLetterOrDigit)]);
        bool Hidden(string cellText, string value, IReadOnlyList<MaskedOutput> masked)
        {
            try
            {
                var input = new QueryResult(["v"], [new object?[] { cellText }], false, 0);
                var cell = masker.Mask(input, masked, policy).Rows[0][0]?.ToString() ?? "";
                return !Strip(cell).Contains(Strip(value), StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception) { return false; }
        }

        results.Add(("Value in a masked column", Hidden(Canary, Canary, [new MaskedOutput(0, column)])));
        foreach (var pack in policy.PiiPacks)
        {
            if (!Samples.TryGetValue(pack, out var samples))
            {
                results.Add(($"{pack}: no self-test samples", false));
                continue;
            }
            foreach (var (kind, value) in samples)
            {
                results.Add(($"{pack}: {kind} alone in a cell", Hidden(value, value, [])));
                results.Add(($"{pack}: {kind} inside a sentence", Hidden($"Note: {value} given by the caller.", value, [])));
            }
        }
        return results;
    }

    public static async Task<(string Text, bool Passed)> BuildAsync(
        string configPath, DocentConfig config, string connection, Components components, CancellationToken ct)
    {
        var policy = config.Policy;
        var md = new StringBuilder();
        var passed = true;
        void Line(string text = "") => md.Append(text).Append('\n');

        Line("# Docent proof report");
        Line();
        Line($"Generated {DateTimeOffset.UtcNow:O} by Docent {typeof(ProofReport).Assembly.GetName().Version?.ToString(3)}.");
        Line("Docent reduces risk; it does not remove it.");
        Line($"Database engine: {Engines.Name(config.Engine)}.");

        Line();
        Line("## 1. Database permissions");
        Line();
        try
        {
            var report = await components.Preflight(connection, policy).CheckAsync(ct);
            passed &= report.Safe;
            Line(report.Safe ? "Result: PASS. The preflight checks passed." : "Result: FAIL. `docent serve` will refuse to start.");
            Line();
            Line("````text");
            Line(report.Text.TrimEnd());
            Line("````");
            var loaded = await components.LoadCatalog(connection, ct);
            ConfigLoader.CheckAgainstCatalog(policy, loaded);
            Line();
            Line($"Objects that can be queried: {loaded.Catalog.All.Count}. Left out because they cannot be checked or read: {loaded.Excluded.Count}.");
            foreach (var (name, reason) in loaded.Excluded) Line($"- {name}: {reason}");
        }
        catch (ConfigException ex)
        {
            passed = false;
            Line($"Result: FAIL. {ex.Message}");
        }
        catch (Exception ex)
        {
            passed = false;
            Line($"Result: FAIL. The database could not be checked ({ex.GetType().Name}).");
        }

        Line();
        Line("## 2. Policy");
        Line();
        Line($"- Policy hash (SHA-256): `{PolicyHash(policy)}`");
        Line($"- Config file hash (SHA-256): `{Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(configPath)))}`");
        Line($"- Denied tables: {List(policy.DenyTables.Select(t => t.ToString()))}");
        Line($"- Denied columns: {List(policy.DenyColumns.Select(c => $"{c.Table}.{c.Column}"))}");
        Line($"- Masked columns: {List(policy.MaskColumns.Select(c => $"{c.Table}.{c.Column}"))}");
        Line($"- Free-text columns (selectable and pattern-scanned; no functions or filters): {List(policy.TextColumns.Select(c => $"{c.Table}.{c.Column}"))}");
        Line($"- PII recogniser packs: {List(policy.PiiPacks)}");
        if (config.Engine == Engine.SqlServer)
            Line($"- NOLOCK allowed: {(policy.AllowNoLock ? "yes (queries may read uncommitted data)" : "no")}");
        Line($"- GROUP BY on masked columns: {(policy.AllowGroupByMasked ? "yes (reveals how often each value occurs)" : "no")}");
        Line(!policy.AllowIndexOrderLeak
            ? "- Row-order protection: on."
            : "- **WEAKENED PROTECTION: `allow_index_order_leak: true`.** Queries are not refused on tables whose rows "
                + "are kept or indexed in the order of a denied, masked or free-text column"
                + (config.Engine == Engine.Postgres ? ", and index scans are not turned off" : "")
                + ". The order of rows can then show how the hidden values rank. `docent check` names the tables.");
        Line($"- Limits: {policy.MaxRows} rows, {policy.MaxChars} characters, {policy.TimeoutMs} ms per query, {policy.LockTimeoutMs} ms lock wait, "
            + (config.Engine == Engine.MySql ? "no query cost limit (MySQL has none, so only the time limit stops an expensive query)"
                : policy.QueryCostLimit == 0 ? "no query cost limit" : $"estimated query cost up to {policy.QueryCostLimit}"));

        Line();
        Line("## 3. Masking self-test");
        Line();
        Line("Invented values are passed through the masker with this policy. It shows these cases work; "
            + "it does not show that every personal value in your data will be recognised.");
        Line();
        Line("Outside masked columns, only these are recognised: email addresses; with `india`, PAN, GSTIN, Aadhaar "
            + "and Indian mobile numbers; with `uae`, Emirates ID and UAE mobile numbers. Names, addresses, bank accounts and IBANs are not.");
        Line();
        Line("| Case | Result |");
        Line("|---|---|");
        foreach (var (check, ok) in SelfTest(components.Masker, policy))
        {
            passed &= ok;
            Line($"| {check} | {(ok ? "PASS" : "FAIL")} |");
        }

        Line();
        Line("## 4. Where data goes");
        Line();
        Line("- The AI application (the MCP client) talks to Docent over stdin and stdout. Either the application starts "
            + "Docent on the computer it runs on, or it runs `ssh` and Docent starts on a server, so that queries and "
            + "results cross the network over SSH. This report cannot tell which is in use.");
        Line($"- Docent connects to {Engines.Name(config.Engine)} with the connection string in the environment variable "
            + $"`{config.ConnectionEnv}`. Docent does not write it to any file.");
        Line("- **Rows that a query returns, table and column names, and dictionary descriptions go to the AI application, "
            + "and from there to its AI provider.** Masking applies to the listed columns and to recognised patterns only; "
            + "everything else is sent as it is. The provider's terms decide what happens to it.");
        Line("- **Prompt injection:** text stored in database records can be written to look like instructions to the AI. "
            + "Docent sends database content inside a block marked as untrusted data and tells the AI not to follow "
            + "instructions in it. It cannot enforce that. Do not give the same chat tools that can send or publish "
            + "(email, chat messages, web requests, file uploads).");
        Line("- Docent has no telemetry and, apart from the database connection, opens no network connection of its own.");
        Line($"- Each tool call is recorded in `{config.AuditFile}` before its reply is sent: time, OS user and AI client, "
            + "SQL text, outcome, tables, row count and duration. Result rows are not recorded. The SQL text is recorded "
            + "as sent, so a personal value typed into a WHERE clause is in the log.");

        Line();
        Line("## 5. Audit log");
        Line();
        if (!File.Exists(config.AuditFile) && !File.Exists(config.AuditFile + ".head"))
            Line("No audit log yet: Docent has not served a call with this config.");
        else
        {
            var audit = await AuditLog.VerifyAsync(config.AuditFile, ct);
            passed &= audit.Ok;
            Line($"Result: {(audit.Ok ? "PASS" : "FAIL")}. {audit.Message}");
        }
        Line();
        Line("The chain shows edited, reordered or removed lines. Its hashes are not keyed: someone able to rewrite "
            + "both the log and its .head file can rebuild it. Keeping a copy of the head hash elsewhere lets you detect that.");

        Line();
        Line($"## Overall: {(passed ? "all checks passed" : "one or more checks FAILED")}");
        return (md.ToString(), passed);
    }

    private static string List(IEnumerable<string> items)
    {
        var all = items.ToList();
        return all.Count == 0 ? "none" : string.Join(", ", all.Select(i => $"`{i}`"));
    }
}
