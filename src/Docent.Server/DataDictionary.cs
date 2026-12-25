using System.Text;
using System.Text.RegularExpressions;
using Docent.Core;
using YamlDotNet.RepresentationModel;

namespace Docent.Server;

/// <summary>What the policy lets the AI learn about. Denied things are absent, not marked.</summary>
public sealed class Visibility
{
    private readonly Policy _policy;
    private readonly Regex? _hiddenNames;
    private readonly Dictionary<TableName, CatalogObject> _byName = [];

    public IReadOnlyList<CatalogObject> Objects { get; }

    public Visibility(Policy policy, ICatalog catalog)
    {
        _policy = policy = policy.CoveringComputed(catalog);
        bool Denied(CatalogObject o) =>
            policy.DenyTables.Contains(o.Name) || o.BaseTables.Any(policy.DenyTables.Contains);
        Objects = [.. catalog.All.Where(o => !Denied(o))
            .OrderBy(o => o.Name.Schema, StringComparer.OrdinalIgnoreCase)
            .ThenBy(o => o.Name.Name, StringComparer.OrdinalIgnoreCase)];
        foreach (var o in Objects) _byName.TryAdd(o.Name, o);

        var names = policy.DenyTables.Select(t => t.Name)
            .Concat(catalog.All.Where(Denied).Select(o => o.Name.Name))
            .Concat(policy.DenyColumns.Select(c => c.Column))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(Regex.Escape).ToList();
        if (names.Count > 0)
            _hiddenNames = new Regex($@"(?<![\p{{L}}\p{{N}}_])(?:{string.Join('|', names)})(?![\p{{L}}\p{{N}}_])",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    public CatalogObject? Find(TableName name) => _byName.GetValueOrDefault(name);

    /// <summary>
    /// Whether the text holds a hidden name that nothing visible also has. For example queries, where a
    /// column of a visible table may share its name with a denied one.
    /// </summary>
    public bool NamesOnlyHidden(string text)
    {
        if (_hiddenNames is null) return false;
        var visible = Objects.SelectMany(o => Columns(o).Append(o.Name.Name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return _hiddenNames.Matches(text).Any(m => !visible.Contains(m.Value));
    }

    public IEnumerable<string> Columns(CatalogObject o) =>
        o.Columns.Where(c => !_policy.DenyColumns.Contains(new ColumnName(o.Name, c), ColumnComparer.Instance));

    public bool IsMasked(TableName table, string column) =>
        _policy.MaskColumns.Contains(new ColumnName(table, column), ColumnComparer.Instance);

    public bool IsFreeText(TableName table, string column) =>
        _policy.TextColumns.Contains(new ColumnName(table, column), ColumnComparer.Instance);

    public bool MentionsHidden(string text) => _hiddenNames?.IsMatch(text) == true;

    private sealed class ColumnComparer : IEqualityComparer<ColumnName>
    {
        public static readonly ColumnComparer Instance = new();
        public bool Equals(ColumnName? a, ColumnName? b) =>
            a is not null && b is not null && a.Table == b.Table
            && string.Equals(a.Column, b.Column, StringComparison.OrdinalIgnoreCase);
        public int GetHashCode(ColumnName c) =>
            HashCode.Combine(c.Table, StringComparer.OrdinalIgnoreCase.GetHashCode(c.Column));
    }
}

/// <summary>Hand-written meanings for cryptic table and column names.</summary>
public sealed class DataDictionary
{
    public sealed record Table(string? Description, IReadOnlyDictionary<string, string> Columns);

    /// <summary>Columns are pairs of (column of From, column of To); more than one for a compound key.</summary>
    public sealed record Join(
        TableName From, TableName To, IReadOnlyList<(string From, string To)> Columns, string? Note);

    public sealed record Example(string Question, string Sql);

    /// <summary>An example the gate accepted, with what it reads.</summary>
    public sealed record Approved(Example Example, IReadOnlyList<TableName> Tables);

    private readonly Dictionary<TableName, Table> _tables;
    private readonly IReadOnlyList<Join> _joins;
    private readonly IReadOnlyList<Example> _examples;

    private DataDictionary(Dictionary<TableName, Table> tables, IReadOnlyList<Join> joins, IReadOnlyList<Example> examples) =>
        (_tables, _joins, _examples) = (tables, joins, examples);

    public static DataDictionary Empty { get; } = new([], [], []);

    public static DataDictionary Load(string path) =>
        File.Exists(path)
            ? Parse(File.ReadAllText(path, Encoding.UTF8))
            : throw new ConfigException($"Dictionary file not found: {path}");

    public static DataDictionary Parse(string yaml)
    {
        var root = Yaml.Map(Yaml.Root(yaml, "dictionary"), "dictionary", ["tables", "joins", "examples"]);
        var tables = new Dictionary<TableName, Table>();
        var joins = root.TryGetValue("joins", out var j) ? Items(j, "joins").Select(ParseJoin).ToList() : [];
        var examples = root.TryGetValue("examples", out var e) ? Items(e, "examples").Select(ParseExample).ToList() : [];
        if (!root.TryGetValue("tables", out var node)) return new(tables, joins, examples);
        foreach (var (name, body) in Yaml.Map(node, "tables"))
        {
            var fields = Yaml.Map(body, name, ["description", "columns"]);
            var columns = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (fields.TryGetValue("columns", out var cols))
                foreach (var (column, text) in Yaml.Map(cols, $"{name} columns"))
                    if (!columns.TryAdd(column, Yaml.Str(text, $"{name}.{column}")))
                        throw new ConfigException($"dictionary: column {name}.{column} appears twice.");
            var description = fields.TryGetValue("description", out var d) ? Yaml.Str(d, $"{name} description") : null;
            if (!tables.TryAdd(Names.Table(name, "dictionary"), new(description, columns)))
                throw new ConfigException($"dictionary: table {name} appears twice.");
        }
        return new(tables, joins, examples);
    }

    private static IEnumerable<YamlNode> Items(YamlNode node, string what) =>
        node is YamlSequenceNode sequence
            ? sequence.Children
            : throw new ConfigException($"dictionary: {what} must be a list; write [] for none.");

    private static Join ParseJoin(YamlNode node)
    {
        var fields = Yaml.Map(node, "each join", ["from", "to", "columns", "note"]);
        TableName Side(string key) => fields.TryGetValue(key, out var n)
            ? Names.Table(Yaml.Str(n, key), "dictionary join")
            : throw new ConfigException($"dictionary: every join needs '{key}'.");
        var columns = fields.TryGetValue("columns", out var c)
            ? Yaml.Map(c, "join columns").Select(p => (p.Key, Yaml.Str(p.Value, $"join column {p.Key}"))).ToList()
            : [];
        if (columns.Count == 0)
            throw new ConfigException("dictionary: every join needs 'columns' as 'column_of_from: column_of_to'.");
        return new(Side("from"), Side("to"), columns,
            fields.TryGetValue("note", out var note) ? Yaml.Str(note, "join note") : null);
    }

    private static Example ParseExample(YamlNode node)
    {
        var fields = Yaml.Map(node, "each example", ["question", "sql"]);
        string Field(string key) => fields.TryGetValue(key, out var n)
            ? Yaml.Str(n, key).Trim()
            : throw new ConfigException($"dictionary: every example needs '{key}'.");
        return new(Field("question"), Field("sql"));
    }

    /// <summary>
    /// Checks every example with the gate, under the policy it will be served with. One that fails stops
    /// Docent: an approved example that is refused, or that names a denied thing, is a mistake to fix.
    /// </summary>
    public IReadOnlyList<Approved> Approve(IQueryGate gate, Policy policy, ICatalog catalog, Visibility view)
    {
        var approved = new List<Approved>();
        var problems = new List<string>();
        foreach (var (example, number) in _examples.Select((x, i) => (x, i + 1)))
        {
            var decision = gate.Check(example.Sql, policy, catalog);
            if (!decision.Allowed) problems.Add($"example {number} ({example.Question}): {decision.Reason}");
            else if (view.NamesOnlyHidden(example.Question + "\n" + example.Sql))
                problems.Add($"example {number}: it names a denied table or column, in its question, a comment or a literal.");
            else approved.Add(new(example, decision.Tables));
        }
        return problems.Count == 0
            ? approved
            : throw new ConfigException("The dictionary has examples that cannot be served:\n  " + string.Join("\n  ", problems));
    }

    /// <summary>The join paths to or from a table that the AI may learn and use.</summary>
    public IReadOnlyList<Join> Joins(TableName table, Visibility view) =>
        [.. _joins.Where(j => (j.From.Equals(table) || j.To.Equals(table)) && Problem(j, view) is null)
            .Select(j => j with { Note = Safe(j.Note, view) })];

    // A join on a hidden column would reveal it; one on a masked or free-text column would be refused.
    private static string? Problem(Join join, Visibility view)
    {
        if (view.Find(join.From) is not { } from || view.Find(join.To) is not { } to)
            return "a table is unknown or denied";
        foreach (var (left, right) in join.Columns)
            foreach (var (o, column) in new[] { (from, left), (to, right) })
            {
                if (!view.Columns(o).Contains(column, StringComparer.OrdinalIgnoreCase))
                    return "a column is unknown or denied";
                if (view.IsMasked(o.Name, column) || view.IsFreeText(o.Name, column))
                    return $"{o.Name}.{column} is masked or free text, so a join on it is refused";
            }
        return null;
    }

    public string? Describe(TableName table, Visibility view) =>
        view.Find(table) is not null && _tables.TryGetValue(table, out var t) ? Safe(t.Description, view) : null;

    public string? Describe(TableName table, string column, Visibility view) =>
        view.Find(table) is { } o
        && view.Columns(o).Contains(column, StringComparer.OrdinalIgnoreCase)
        && _tables.TryGetValue(table, out var t)
        && t.Columns.TryGetValue(column, out var text) ? Safe(text, view) : null;

    /// <summary>Free text that names a denied thing is dropped whole.</summary>
    private static string? Safe(string? text, Visibility view) =>
        text is null || view.MentionsHidden(text) ? null : text;

    /// <summary>Entries the AI will never see, for the operator to fix.</summary>
    public IReadOnlyList<string> Warnings(Visibility view)
    {
        var warnings = new List<string>();
        foreach (var join in _joins)
        {
            if (Problem(join, view) is { } problem) warnings.Add($"join {join.From} to {join.To}: not shown ({problem}).");
            else if (join.Note is not null && view.MentionsHidden(join.Note))
                warnings.Add($"join {join.From} to {join.To}: note names a denied object, so it is not shown.");
        }
        foreach (var (name, t) in _tables)
        {
            if (view.Find(name) is not { } o)
            {
                warnings.Add($"{name}: not shown (unknown or denied).");
                continue;
            }
            if (t.Description is not null && view.MentionsHidden(t.Description))
                warnings.Add($"{name}: description names a denied object, so it is not shown.");
            var visible = view.Columns(o).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var (column, text) in t.Columns)
            {
                if (!visible.Contains(column)) warnings.Add($"{name}.{column}: not shown (unknown or denied).");
                else if (view.MentionsHidden(text)) warnings.Add($"{name}.{column}: description names a denied object, so it is not shown.");
            }
        }
        return warnings;
    }
}
