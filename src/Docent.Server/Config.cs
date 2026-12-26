using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Docent.Core;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Docent.Server;

/// <summary>A config, dictionary or startup problem. The message is shown to the operator.</summary>
public sealed class ConfigException(string message) : Exception(message);

public sealed record DocentConfig(
    Policy Policy,
    string ConnectionEnv,
    string AuditFile,
    string? DictionaryFile,
    Engine Engine = Engine.SqlServer);

public static partial class ConfigLoader
{
    private static readonly string[] Keys =
    [
        "connection_env", "audit_file", "dictionary", "deny_tables", "deny_columns", "mask_columns", "text_columns",
        "allow_nolock", "allow_group_by_masked", "allow_index_order_leak",
        "max_rows", "max_chars", "max_columns", "max_concurrent_queries", "timeout_ms", "lock_timeout_ms", "query_cost_limit",
        "pii_packs", "engine",
    ];

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex EnvName();

    public static DocentConfig Load(string path, IReadOnlyCollection<string> knownPiiPacks)
    {
        var full = Path.GetFullPath(path);
        if (!File.Exists(full)) throw new ConfigException($"Config file not found: {full}");
        return Parse(File.ReadAllText(full, Encoding.UTF8), Path.GetDirectoryName(full)!, knownPiiPacks);
    }

    /// <summary>Relative paths are resolved against the config's folder, not the client's working folder.</summary>
    public static DocentConfig Parse(string yaml, string baseDir, IReadOnlyCollection<string> knownPiiPacks)
    {
        var root = Yaml.Root(yaml, "config");
        var map = Yaml.Map(root, "config", Keys);
        var d = new Policy();
        var engine = map.TryGetValue("engine", out var en)
            ? Engines.Parse(Yaml.Str(en, "engine")) : Engine.SqlServer;

        var env = map.TryGetValue("connection_env", out var e) ? Yaml.Str(e, "connection_env") : "DOCENT_CONNECTION";
        // The value is not echoed: people paste connection strings here by mistake.
        if (!EnvName().IsMatch(env))
            throw new ConfigException("connection_env must be the NAME of an environment variable, not a connection string.");

        string Resolve(YamlNode n, string key) => Yaml.Str(n, key) is var file && !file.Contains('\0')
            ? Path.GetFullPath(file, baseDir)
            : throw new ConfigException($"{key} is not a usable file path.");
        int Int(string key, int fallback, int min, int max) =>
            map.TryGetValue(key, out var n) ? Yaml.Int(n, key, min, max) : fallback;

        var packs = d.PiiPacks;
        if (map.TryGetValue("pii_packs", out var p))
        {
            packs = [.. Yaml.List(p, "pii_packs").Select(s => s.ToLowerInvariant())];
            var bad = packs.FirstOrDefault(x => !knownPiiPacks.Contains(x));
            if (bad is not null)
                throw new ConfigException($"pii_packs: unknown pack '{bad}'. Known: {string.Join(", ", knownPiiPacks)}.");
        }

        List<TableName> Tables(string key) => map.TryGetValue(key, out var n)
            ? [.. Yaml.List(n, key).Select(s => Names.Table(s, key))] : [];
        List<ColumnName> Columns(string key) => map.TryGetValue(key, out var n)
            ? [.. Yaml.List(n, key).Select(s => Names.Column(s, key))] : [];

        var nolock = map.TryGetValue("allow_nolock", out var a) && Yaml.Bool(a, "allow_nolock");
        if (nolock && engine != Engine.SqlServer)
            throw new ConfigException($"allow_nolock is a SQL Server setting; remove it for {Engines.Name(engine)}.");
        var cost = Int("query_cost_limit", Engines.DefaultCostLimit(engine), 0, Engines.MaxCostLimit(engine));
        // Accepting a number that nothing applies would look like protection.
        if (cost != 0 && engine == Engine.MySql)
            throw new ConfigException("MySQL has no estimated-cost limit; remove query_cost_limit or set it to 0.");

        var policy = new Policy
        {
            DenyTables = Tables("deny_tables"),
            DenyColumns = Columns("deny_columns"),
            MaskColumns = Columns("mask_columns"),
            TextColumns = Columns("text_columns"),
            AllowNoLock = nolock,
            AllowGroupByMasked = map.TryGetValue("allow_group_by_masked", out var g) && Yaml.Bool(g, "allow_group_by_masked"),
            AllowIndexOrderLeak = map.TryGetValue("allow_index_order_leak", out var io)
                && Yaml.Bool(io, "allow_index_order_leak"),
            MaxRows = Int("max_rows", d.MaxRows, 1, 100_000),
            MaxChars = Int("max_chars", d.MaxChars, 1_000, 10_000_000),
            MaxColumns = Int("max_columns", d.MaxColumns, 1, 4_096),
            MaxConcurrentQueries = Int("max_concurrent_queries", d.MaxConcurrentQueries, 1, 64),
            TimeoutMs = Int("timeout_ms", d.TimeoutMs, 100, 600_000),
            LockTimeoutMs = Int("lock_timeout_ms", d.LockTimeoutMs, 0, 600_000),
            QueryCostLimit = cost,
            PiiPacks = packs,
        };

        return new DocentConfig(
            policy,
            env,
            map.TryGetValue("audit_file", out var af) ? Resolve(af, "audit_file") : Path.GetFullPath("docent-audit.jsonl", baseDir),
            map.TryGetValue("dictionary", out var df) ? Resolve(df, "dictionary") : null,
            engine);
    }

    /// <summary>
    /// A misspelt deny or mask entry would protect nothing without a sign, so every one must match
    /// something this login can see.
    /// </summary>
    public static void CheckAgainstCatalog(Policy policy, LoadedCatalog loaded)
    {
        var catalog = loaded.Catalog;
        // Left-out objects are real and already unqueryable; their columns are not known.
        var excluded = loaded.Excluded.Select(e => e.Name).ToHashSet();
        var problems = new List<string>();
        foreach (var t in policy.DenyTables)
            if (catalog.Find(t) is null && !excluded.Contains(t)) problems.Add($"deny_tables: {t} not found");
        foreach (var (key, list) in new[] { ("deny_columns", policy.DenyColumns), ("mask_columns", policy.MaskColumns), ("text_columns", policy.TextColumns) })
            foreach (var c in list)
            {
                if (excluded.Contains(c.Table)) continue;
                var obj = catalog.Find(c.Table);
                if (obj is null) problems.Add($"{key}: table {c.Table} not found");
                else if (!obj.Columns.Contains(c.Column, StringComparer.OrdinalIgnoreCase))
                    problems.Add($"{key}: column {c.Table}.{c.Column} not found");
            }
        if (problems.Count > 0)
            throw new ConfigException(
                "The policy names things the database does not show to this login. Fix the spelling or remove them:\n  "
                + string.Join("\n  ", problems));
    }
}

/// <summary>Parses schema.table and schema.table.column, with optional [brackets].</summary>
public static partial class Names
{
    [GeneratedRegex(@"\G(?:\[(?<b>(?:[^\]]|\]\])+)\]|(?<p>[^.\[\]\s]+))(?<dot>\.|$)")]
    private static partial Regex Part();

    public static IReadOnlyList<string>? Split(string text)
    {
        var parts = new List<string>();
        var at = 0;
        while (at < text.Length)
        {
            var m = Part().Match(text, at);
            if (!m.Success) return null;
            parts.Add(m.Groups["b"].Success ? m.Groups["b"].Value.Replace("]]", "]") : m.Groups["p"].Value);
            at = m.Index + m.Length;
            if (at == text.Length && m.Groups["dot"].Value == ".") return null;
        }
        return parts.Count == 0 ? null : parts;
    }

    public static TableName Table(string text, string key) =>
        Split(text) is [var s, var n]
            ? new TableName(s, n)
            : throw new ConfigException($"{key}: '{text}' must be written as schema.table.");

    public static ColumnName Column(string text, string key) =>
        Split(text) is [var s, var n, var c]
            ? new ColumnName(new TableName(s, n), c)
            : throw new ConfigException($"{key}: '{text}' must be written as schema.table.column.");
}

/// <summary>Strict reading of the YAML node tree: nothing is coerced or ignored.</summary>
internal static class Yaml
{
    public static YamlNode Root(string text, string what)
    {
        var stream = new YamlStream();
        try { stream.Load(new StringReader(text)); }
        catch (YamlException ex)
        {
            throw new ConfigException($"The {what} is not valid YAML (line {ex.Start.Line}): duplicate key or syntax error.");
        }
        if (stream.Documents.Count != 1) throw new ConfigException($"The {what} must hold exactly one YAML document.");
        return stream.Documents[0].RootNode;
    }

    public static Dictionary<string, YamlNode> Map(YamlNode node, string what, IReadOnlyCollection<string>? allowed = null)
    {
        if (node is not YamlMappingNode m) throw new ConfigException($"{what} must be a set of 'key: value' lines.");
        var result = new Dictionary<string, YamlNode>(StringComparer.Ordinal);
        foreach (var (k, v) in m.Children)
        {
            var key = Str(k, $"a key in {what}");
            if (allowed is not null && !allowed.Contains(key))
                throw new ConfigException($"{what}: unknown key '{key}'. Allowed: {string.Join(", ", allowed)}.");
            if (!result.TryAdd(key, v)) throw new ConfigException($"{what}: key '{key}' appears twice.");
        }
        return result;
    }

    public static string Str(YamlNode node, string key)
    {
        if (node is YamlScalarNode { Value: { } v } s && !string.IsNullOrWhiteSpace(v)
            && !(s.Style == ScalarStyle.Plain && v is "~" or "null" or "Null" or "NULL"))
            return v;
        throw new ConfigException($"{key} needs a text value.");
    }

    public static bool Bool(YamlNode node, string key) =>
        node is YamlScalarNode { Style: ScalarStyle.Plain, Value: "true" or "false" } s
            ? s.Value == "true"
            : throw new ConfigException($"{key} must be true or false.");

    public static int Int(YamlNode node, string key, int min, int max) =>
        node is YamlScalarNode { Style: ScalarStyle.Plain } s
        && int.TryParse(s.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= min && n <= max
            ? n
            : throw new ConfigException($"{key} must be a whole number from {min} to {max}.");

    public static IReadOnlyList<string> List(YamlNode node, string key) =>
        node is YamlSequenceNode seq
            ? [.. seq.Children.Select(c => Str(c, $"each item of {key}"))]
            : throw new ConfigException($"{key} must be a list; write [] for none.");
}
