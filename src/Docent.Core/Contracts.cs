namespace Docent.Core;

/// <summary>A table or view name. Comparisons ignore case, like a default SQL Server collation.</summary>
public sealed record TableName(string Schema, string Name)
{
    public bool Equals(TableName? other) =>
        other is not null
        && string.Equals(Schema, other.Schema, StringComparison.OrdinalIgnoreCase)
        && string.Equals(Name, other.Name, StringComparison.OrdinalIgnoreCase);

    public override int GetHashCode() => HashCode.Combine(
        StringComparer.OrdinalIgnoreCase.GetHashCode(Schema),
        StringComparer.OrdinalIgnoreCase.GetHashCode(Name));

    public override string ToString() => $"{Schema}.{Name}";
}

public sealed record ColumnName(TableName Table, string Column);

public sealed record Policy
{
    public IReadOnlyList<TableName> DenyTables { get; init; } = [];
    /// <summary>Any reference to these, including through *, is rejected.</summary>
    public IReadOnlyList<ColumnName> DenyColumns { get; init; } = [];
    /// <summary>Allowed only as bare projections; values come back masked.</summary>
    public IReadOnlyList<ColumnName> MaskColumns { get; init; } = [];
    /// <summary>
    /// Free-text columns that may hold IDs: bare projection only (still pattern-scanned); no functions
    /// or filters. In a UNION a masked column outranks a text column.
    /// </summary>
    public IReadOnlyList<ColumnName> TextColumns { get; init; } = [];
    public bool AllowNoLock { get; init; }
    /// <summary>
    /// Off by default. When on, a masked column may appear in GROUP BY if it is also projected, and
    /// it comes back as a stable keyed label so two different values never merge. Reveals frequency.
    /// </summary>
    public bool AllowGroupByMasked { get; init; }
    /// <summary>
    /// Off by default: a table with an index sorted by a protected column is then refused (SQL Server), because
    /// the order of rows can show how the hidden values rank.
    /// </summary>
    public bool AllowIndexOrderLeak { get; init; }
    /// <summary>
    /// Set per query by the server: result positions that count a fixed amount towards <see cref="MaxChars"/>,
    /// so the cut-off does not depend on how long a masked value is.
    /// </summary>
    public IReadOnlyList<int> FixedCostColumns { get; init; } = [];
    public int MaxRows { get; init; } = 500;
    public int MaxChars { get; init; } = 100_000;
    /// <summary>A result with more columns than this is refused.</summary>
    public int MaxColumns { get; init; } = 500;
    /// <summary>The longest result, as JSON, that is sent. Escaping and masked values are not counted by <see cref="MaxChars"/>.</summary>
    public long MaxReplyChars => Math.Max(2L * MaxChars, 4_000_000);
    /// <summary>Queries running at once in one server. One more is refused as busy.</summary>
    public int MaxConcurrentQueries { get; init; } = 8;
    public int TimeoutMs { get; init; } = 15_000;
    public int LockTimeoutMs { get; init; } = 3_000;
    /// <summary>
    /// A query the database estimates to cost more than this is not started. SQL Server
    /// (QUERY_GOVERNOR_COST_LIMIT) and PostgreSQL (EXPLAIN) count in unrelated units; MySQL has no such
    /// limit and ignores it. 0 turns the check off.
    /// </summary>
    public int QueryCostLimit { get; init; } = 1000;
    /// <summary>Recogniser packs for the result scan, for example "india", "uae".</summary>
    public IReadOnlyList<string> PiiPacks { get; init; } = ["india"];

    /// <summary>
    /// The same policy plus the rules that computed columns inherit: a plain copy of a ruled column gets
    /// its rules, and anything else computed from one is denied, as in a view.
    /// </summary>
    public Policy CoveringComputed(ICatalog catalog)
    {
        var deny = DenyColumns.ToList();
        var mask = MaskColumns.ToList();
        var text = TextColumns.ToList();

        static bool Has(List<ColumnName> rules, TableName table, string column) => rules.Any(r =>
            r.Table.Equals(table) && string.Equals(r.Column, column, StringComparison.OrdinalIgnoreCase));
        static bool Add(List<ColumnName> rules, TableName table, string column)
        {
            if (Has(rules, table, column)) return false;
            rules.Add(new(table, column));
            return true;
        }

        var computed = catalog.All.SelectMany(o => o.Computed.Select(c => (Table: o.Name, Column: c))).ToList();
        // Repeats until nothing changes, so a computed column over another one is covered too.
        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var (table, column) in computed)
            {
                var ruled = column.Reads.Where(r => Has(deny, table, r) || Has(mask, table, r) || Has(text, table, r))
                    .ToList();
                if (ruled.Count == 0) continue;
                if (!column.PlainCopy || ruled.Any(r => Has(deny, table, r)))
                {
                    changed |= Add(deny, table, column.Name);
                    continue;
                }
                if (ruled.Any(r => Has(mask, table, r))) changed |= Add(mask, table, column.Name);
                if (ruled.Any(r => Has(text, table, r))) changed |= Add(text, table, column.Name);
            }
        }

        return this with { DenyColumns = deny, MaskColumns = mask, TextColumns = text };
    }

    /// <summary>
    /// Whether rows read from this object may come in an order that follows a denied, masked or free-text
    /// column. Call it on the policy that covers computed columns.
    /// </summary>
    public bool OrderShowsProtected(CatalogObject found) => !AllowIndexOrderLeak && found.IndexKeys.Any(key =>
        DenyColumns.Concat(MaskColumns).Concat(TextColumns).Any(rule =>
            string.Equals(rule.Column, key.Column, StringComparison.OrdinalIgnoreCase)
            // A rule written for a synonym is a rule about the columns of its table.
            && (rule.Table.Equals(key.Table) || (found.Kind == ObjectKind.Synonym && rule.Table.Equals(found.Name)))));
}

public enum ObjectKind { Table, View, Synonym }

/// <summary>
/// A computed column and the columns of its own table that its expression reads. It may list more than it
/// reads, never fewer. PlainCopy means the expression is nothing but that one column.
/// </summary>
public sealed record ComputedColumn(string Name, IReadOnlyList<string> Reads, bool PlainCopy);

/// <summary>
/// What the database says an object is. BaseTables lists every table a view or synonym reads,
/// fully expanded; for a table it holds the table itself. Columns are in ordinal order.
/// </summary>
public sealed record CatalogObject(
    TableName Name,
    ObjectKind Kind,
    IReadOnlyList<string> Columns,
    IReadOnlyList<TableName> BaseTables)
{
    /// <summary>
    /// For a view, its CREATE VIEW text, so the gate can trace each output column to its sources.
    /// Null when unreadable; the gate then rejects the view if it reads restricted or masked columns.
    /// </summary>
    public string? Definition { get; init; }

    /// <summary>For a table, or a synonym for one, its computed columns.</summary>
    public IReadOnlyList<ComputedColumn> Computed { get; init; } = [];

    /// <summary>
    /// The type family of each column, in the order of <see cref="Columns"/>. Values of one family convert to each
    /// other without failing or changing kind. Empty means unknown.
    /// </summary>
    public IReadOnlyList<string> Families { get; init; } = [];

    /// <summary>Columns of the tables behind this object whose order the rows read from it can follow.</summary>
    public IReadOnlyList<ColumnName> IndexKeys { get; init; } = [];
}

public interface ICatalog
{
    /// <summary>Null means unknown or not fully resolvable. Callers must reject such objects.</summary>
    CatalogObject? Find(TableName name);
    IReadOnlyList<CatalogObject> All { get; }

    /// <summary>
    /// Reads the database again. True only if these objects, and every view, function and synonym they
    /// read through, still have the columns and definitions they had at load. Masks and denials are tied to
    /// that snapshot, so nothing may be returned otherwise. A catalog that cannot tell answers false.
    /// </summary>
    Task<bool> IsCurrentAsync(IReadOnlyList<TableName> tables, CancellationToken ct) => Task.FromResult(false);
}

/// <summary>
/// One output column of an allowed query that the masker treats specially, by zero-based ordinal. With FreeText
/// it is pattern-scanned like any other, but anything in it that is not text is redacted.
/// </summary>
public sealed record MaskedOutput(int Ordinal, ColumnName Source, bool FreeText = false);

public sealed record GateDecision(
    bool Allowed,
    string? Reason,
    IReadOnlyList<TableName> Tables,
    IReadOnlyList<MaskedOutput> Masked)
{
    /// <summary>Output columns holding free text, which are not in <see cref="Masked"/>.</summary>
    public IReadOnlyList<MaskedOutput> FreeText { get; init; } = [];

    /// <summary>
    /// Not null when the database's row order would follow hidden values, so the server must reorder the
    /// masked rows. It lists the output positions the query sorts by.
    /// </summary>
    public IReadOnlyList<int>? SortTies { get; init; }

    public static GateDecision Reject(string reason) => new(false, reason, [], []);
}

public interface IQueryGate
{
    /// <summary>Fails closed: anything not understood is rejected. Never throws for bad SQL.</summary>
    GateDecision Check(string sql, Policy policy, ICatalog catalog);
}

public sealed record QueryResult(
    IReadOnlyList<string> Columns,
    IReadOnlyList<IReadOnlyList<object?>> Rows,
    bool Truncated,
    long DurationMs);

public interface IQueryRunner
{
    /// <summary>
    /// Runs gate-approved SQL in a transaction that is always rolled back, within the policy limits.
    /// Throws <see cref="QueryFailedException"/> with a message that is safe to show the AI.
    /// </summary>
    Task<QueryResult> RunAsync(string sql, Policy policy, CancellationToken ct);
}

/// <summary>Its message must never contain data values, connection strings or server internals.</summary>
public sealed class QueryFailedException(string safeMessage) : Exception(safeMessage);

public interface IResultMasker
{
    /// <summary>Masks the listed ordinals, then pattern-scans every text cell of the result.</summary>
    QueryResult Mask(QueryResult result, IReadOnlyList<MaskedOutput> masked, Policy policy);
}

public sealed record PreflightReport(bool Safe, IReadOnlyList<string> Findings, string Text);

public interface IPreflight
{
    /// <summary>Safe only if the login provably cannot write. An unanswered check counts as unsafe.</summary>
    Task<PreflightReport> CheckAsync(CancellationToken ct);
}

public sealed record AuditEntry(
    DateTimeOffset Time,
    string Client,
    string Sql,
    bool Allowed,
    string? Reason,
    IReadOnlyList<string> Tables,
    int Rows,
    long DurationMs)
{
    /// <summary>Null for the outcome of a call. "intent" is written before a query runs; "repair" records a repair.</summary>
    public string? Phase { get; init; }
    /// <summary>The same on a query's intent and outcome entries.</summary>
    public string? Call { get; init; }
}

public interface IAuditLog
{
    /// <summary>Returns only once the entry is on disk. If it throws, no data may be returned.</summary>
    Task AppendAsync(AuditEntry entry, CancellationToken ct);
}
