using System.Text.RegularExpressions;
using Docent.Core;

namespace Docent.MySql.Gate;

/// <summary>A column of a FROM source or a query result, with the rule that follows its value.</summary>
internal sealed record Col(string? Name, ColumnName? Mask = null, ColumnName? Deny = null, ColumnName? Text = null)
{
    /// <summary>Its type family, as the catalog gives it. Null when not known.</summary>
    public string? Family { get; init; }

    /// <summary>The column whose rule lets this value be copied as it is, but not used.</summary>
    public ColumnName? CopyOnly => Mask ?? Text;
}

/// <summary>
/// One thing in a FROM clause. Table is set only for a named object used without an alias. CatalogWidth
/// means the number of columns comes from the catalog, which may differ from what the server returns for *
/// (invisible columns, or a table altered since the catalog was read).
/// </summary>
internal sealed record Source(string Exposed, TableName? Table, IReadOnlyList<Col> Columns, bool CatalogWidth);

/// <summary>
/// Aliases are the output names an expression here may refer to. Protected are those among them that stand
/// for a masked or free-text value: the server may prefer such a name to a column, so it is never accepted.
/// </summary>
internal sealed record Scope(
    Scope? Parent,
    IReadOnlyList<Source> Sources,
    IReadOnlyList<string>? Aliases = null,
    IReadOnlyList<string>? Protected = null);

internal sealed record Result(IReadOnlyList<Col> Columns, bool CatalogWidth);

/// <summary>What has been worked out about views during one check.</summary>
internal sealed class ViewTraces
{
    public Dictionary<TableName, IReadOnlyList<Col>> Done { get; } = [];
    public HashSet<TableName> Open { get; } = [];
    /// <summary>The order of the server's rows may follow protected values: a union, or a view that sorts by one.</summary>
    public bool HiddenOrder { get; set; }
    /// <summary>Columns produced by expanding * so far.</summary>
    public int Expanded { get; set; }
}

/// <summary>
/// Walks a SELECT the way the server binds names, so that every column reference is tied to a known column.
/// A masked or free-text value may only be copied as it is; any other use of it is rejected, except that a
/// masked column may be tested with IS [NOT] NULL.
///
/// With viewSchema set it instead reads a view's body. The DBA wrote it, so nothing done inside it is
/// refused; it only records which output columns carry a protected value.
/// </summary>
internal sealed partial class Binder(
    Policy policy, ICatalog catalog, ViewTraces traces, string? defaultSchema, string? viewSchema = null)
{
    /// <summary>What SHOW CREATE VIEW puts around the SELECT. It is cut off, not parsed.</summary>
    [GeneratedRegex(@"\ACREATE\s.*?\sSQL SECURITY (?:DEFINER|INVOKER) VIEW (?:`[^`]*`\.)?`[^`]*` (?:\((?<columns>`[^`]*`(?:,`[^`]*`)*)\) )?AS (?<body>.*?)(?: WITH (?:CASCADED |LOCAL )?CHECK OPTION)?\z",
        RegexOptions.Singleline)]
    private static partial Regex ViewHeader();

    private const int MaxColumns = 4096;
    private const int MaxExpanded = 100_000;

    private bool InView => viewSchema is not null;
    private readonly Dictionary<string, (string Name, Result Result)> _ctes = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<TableName> Tables { get; } = [];
    /// <summary>The SELECTs that group on a masked column, which the policy switch may allow.</summary>
    public HashSet<Select> LabelGroups { get; } = new(ReferenceEqualityComparer.Instance);

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    public IReadOnlyList<Col> Statement(Statement statement)
    {
        foreach (var cte in statement.Ctes)
        {
            if (_ctes.ContainsKey(cte.Name)) throw new Rejected($"'{cte.Name}' is defined twice");
            // Whether such a name means the table or the CTE depends on where it is used.
            if (catalog.All.Any(o => Same(o.Name.Name, cte.Name)))
                throw new Rejected($"'{cte.Name}' is also a table or view name; give the common table expression another name");
            var result = Query(cte.Query, null);
            _ctes[cte.Name] = (cte.Name, result with { Columns = Rename(result.Columns, cte.Columns) });
        }

        return Query(statement.Body, null).Columns;
    }

    // ---- queries ----

    private Result Query(Query query, Scope? outer, bool exists = false)
    {
        switch (query)
        {
            case Select select:
                return Specification(select, outer, exists);

            case Parenthesised parenthesised:
            {
                var inner = Query(parenthesised.Inner, outer, exists);
                Order(parenthesised.OrderBy, inner.Columns, new Scope(outer, []));
                return inner;
            }

            case SetOperation set:
            {
                // EXISTS may ignore a select list, but set operators compare it, so no exemption here.
                var left = Query(set.Left, outer);
                var right = Query(set.Right, outer);
                if (left.Columns.Count != right.Columns.Count) throw new Rejected("set operands have different column counts");
                if (!set.UnionAll)
                {
                    // These compare rows, which answers questions about the hidden value.
                    NoMask(left.Columns, "UNION, EXCEPT or INTERSECT without ALL");
                    NoMask(right.Columns, "UNION, EXCEPT or INTERSECT without ALL");
                }
                else if (!InView && policy.AllowGroupByMasked
                         && left.Columns.Where((c, i) => c.Mask != right.Columns[i].Mask).Any())
                {
                    throw new Rejected("with allow_group_by_masked, UNION ALL cannot mix a masked column with other values");
                }
                // The server converts every part to one type. A protected value converted to another kind
                // gets past the masker.
                if (!InView && left.Columns.Where((c, i) => (c.CopyOnly ?? right.Columns[i].CopyOnly) is not null
                        && (c.Family is null || c.Family != right.Columns[i].Family)).Any())
                    throw new Rejected("UNION ALL can put a masked or free-text column only with columns or quoted "
                        + "text of the same type; keep it in its own query");
                traces.HiddenOrder |= left.Columns.Concat(right.Columns)
                    .Any(c => c.CopyOnly is not null || c.Deny is not null);
                var merged = left.Columns.Select((c, i) => new Col(c.Name, c.Mask ?? right.Columns[i].Mask,
                    c.Deny ?? right.Columns[i].Deny, c.Text ?? right.Columns[i].Text)
                {
                    Family = c.Family == right.Columns[i].Family ? c.Family : null,
                }).ToList();
                Order(set.OrderBy, merged, new Scope(outer, []));
                return new Result(merged, left.CatalogWidth || right.CatalogWidth);
            }

            default:
                throw new Rejected("unsupported kind of query");
        }
    }

    private Result Specification(Select select, Scope? outer, bool exists)
    {
        var sources = new List<Source>();
        foreach (var chain in select.From)
        {
            var joined = new List<Source>();
            foreach (var join in chain.Joins)
            {
                var source = From(join.Table, outer);
                CheckDistinctName(source, sources.Concat(joined), outer);
                joined.Add(source);
                if (join.On is not null) Use(join.On, new Scope(outer, joined.ToList()));
            }
            sources.AddRange(joined);
        }

        var plain = new Scope(outer, sources);

        // Columns copied as they are come first: later expressions must know which names are protected.
        var outputs = new List<Col?>();
        var copied = new List<(Source Source, Col Column)>();
        var computed = new List<(int At, Expr Expression, string? Alias)>();
        var starOverCatalog = false;
        foreach (var item in select.Items)
        {
            if (item.Star is { } qualifier)
                starOverCatalog |= Star(qualifier, sources, outputs, copied, exists);
            else if (item.Expression is ColumnRef reference)
            {
                if (Resolve(reference, plain) is not (var source, { } found))
                    throw new Rejected($"'{reference.Parts[^1]}' is not a column; an output name cannot be selected again");
                copied.Add((source!, found));
                outputs.Add(found with { Name = item.Alias ?? reference.Parts[^1] });
            }
            else
            {
                computed.Add((outputs.Count, item.Expression!, item.Alias));
                outputs.Add(null);
            }
        }

        var names = outputs.OfType<Col>().Where(c => (c.CopyOnly ?? c.Deny) is not null)
            .Select(c => c.Name).OfType<string>().ToList();
        // A subquery in the select list may be given an output name where we would read a column. In a
        // view a computed output can carry a protected value, so there no alias may be named at all.
        var itemNames = InView ? names.Concat(select.Items.Select(i => i.Alias).OfType<string>()).ToList() : names;
        foreach (var (at, expression, alias) in computed)
            outputs[at] = new Col(alias, Deny: Use(expression, new Scope(outer, sources, Protected: itemNames)))
            {
                Family = expression is Literal { Text: not null } ? "text" : null,
            };
        var columns = outputs.Select(c => c!).ToList();
        var aliased = new Scope(outer, sources, columns.Select(c => c.Name).OfType<string>().ToList(), names);

        if (starOverCatalog && !exists && !InView && columns.Any(c => c.CopyOnly is not null))
            throw new Rejected("list the columns instead of * when the query returns masked or free-text columns");

        if (select.Where is not null) Use(select.Where, plain);
        if (GroupBy(select.GroupBy, plain, aliased, columns, copied, exists)) LabelGroups.Add(select);
        // A view may sort or group by what it hides; its rows then come in that order.
        if (InView && (select.Distinct && columns.Any(IsProtected)
                || select.GroupBy.Concat(select.OrderBy).Any(e => ReadsProtected(e, aliased, columns))))
            traces.HiddenOrder = true;
        if (select.Having is not null) Use(select.Having, aliased);
        if (select.Distinct) NoMask(columns, "SELECT DISTINCT");
        Order(select.OrderBy, columns, aliased);
        return new Result(columns, starOverCatalog);
    }

    private static bool IsProtected(Col column) => (column.CopyOnly ?? column.Deny) is not null;

    /// <summary>For a view body, where nothing is refused: whether a sort or group key reaches a protected value.</summary>
    private bool ReadsProtected(Expr key, Scope scope, IReadOnlyList<Col> outputs)
    {
        while (key is Wrapped wrapped) key = wrapped.Inner;
        return key is Literal { Integer: { } text }
            ? int.TryParse(text, out var at) && at >= 1 && at <= outputs.Count && IsProtected(outputs[at - 1])
            : Use(key, scope) is not null;
    }

    /// <summary>True when it groups on a masked column.</summary>
    private bool GroupBy(IReadOnlyList<Expr> items, Scope plain, Scope aliased, IReadOnlyList<Col> outputs,
        List<(Source Source, Col Column)> copied, bool exists)
    {
        var labelled = false;
        foreach (var item in items)
        {
            if (Position(item, outputs, "GROUP BY")) continue;

            if (!InView && policy.AllowGroupByMasked && !exists && item is ColumnRef reference
                && Find(reference, plain) is { Column: { Mask: not null, Text: null } column, Source: var source })
            {
                if (!copied.Any(c => ReferenceEquals(c.Source, source) && ReferenceEquals(c.Column, column)))
                    throw new Rejected($"masked column {column.Mask.Table}.{column.Mask.Column} can be in GROUP BY only if it is also selected");
                if (!plain.Sources.Any(s => ReferenceEquals(s, source)))
                    NoMask([column], "GROUP BY of a subquery");
                labelled = true;
                continue;
            }

            Use(item, aliased);
        }
        return labelled;
    }

    private void Order(IReadOnlyList<Expr> items, IReadOnlyList<Col> outputs, Scope scope)
    {
        if (items.Count == 0) return;
        // A set operation or parenthesised query is sorted by its output names only.
        if (scope.Aliases is null)
            scope = scope with
            {
                Aliases = outputs.Select(c => c.Name).OfType<string>().ToList(),
                Protected = outputs.Where(c => c.CopyOnly is not null).Select(c => c.Name).OfType<string>().ToList(),
            };
        foreach (var item in items)
            if (!Position(item, outputs, "ORDER BY"))
                Use(item, scope);
    }

    /// <summary>An integer in ORDER BY or GROUP BY names an output column, however it is wrapped.</summary>
    private bool Position(Expr item, IReadOnlyList<Col> outputs, string where)
    {
        while (item is Wrapped wrapped) item = wrapped.Inner;
        if (item is not Literal { Integer: { } text }) return false;
        if (!int.TryParse(text, out var position) || position < 1 || position > outputs.Count)
            throw new Rejected($"{where} position is out of range");
        NoMask([outputs[position - 1]], where);
        return true;
    }

    private bool Star(IReadOnlyList<string> qualifier, List<Source> sources, List<Col?> outputs,
        List<(Source, Col)> copied, bool exists)
    {
        IReadOnlyList<Source> picked = sources;
        if (qualifier.Count > 0)
        {
            picked = Matching(sources, qualifier);
            if (picked.Count != 1) throw new Rejected("the table before .* is unknown or ambiguous");
        }
        else if (sources.Count == 0)
        {
            throw new Rejected("SELECT * needs a FROM clause");
        }

        var overCatalog = false;
        foreach (var source in picked)
        {
            overCatalog |= source.CatalogWidth;
            foreach (var column in source.Columns)
            {
                // EXISTS never reads its select list.
                if (column.Deny is not null && !exists && !InView)
                    throw new Rejected($"* includes the restricted column {column.Deny.Table}.{column.Deny.Column}; list the columns you need");
                if (outputs.Count >= MaxColumns || ++traces.Expanded > MaxExpanded)
                    throw new Rejected("* expands to too many columns; list the columns you need");
                outputs.Add(column with { Deny = InView ? column.Deny : null });
                copied.Add((source, column));
            }
        }
        return overCatalog;
    }

    private void NoMask(IEnumerable<Col> columns, string where)
    {
        if (InView || columns.FirstOrDefault(c => c.CopyOnly is not null) is not { CopyOnly: { } rule } column) return;
        var kind = column.Mask is null ? "free-text" : "masked";
        throw new Rejected($"{kind} column {rule.Table}.{rule.Column} cannot be used in {where}");
    }

    // ---- expressions ----

    /// <summary>
    /// Every value reached from here is used, not just copied. In a view, returns a protected column the
    /// value is computed from, if any.
    /// </summary>
    private ColumnName? Use(Expr expression, Scope scope)
    {
        switch (expression)
        {
            case Literal:
                return null;

            case ColumnRef reference:
            {
                if (Resolve(reference, scope).Column is not { } column) return null;
                NoMask([column], "an expression, filter, join, grouping or sort");
                return InView ? column.CopyOnly ?? column.Deny : null;
            }

            case NullTest test:
            {
                // Whether a masked column is empty may be asked, but only of the column itself.
                if (Resolve(test.Column, scope).Column is not { } column) return null;
                if (column.Text is not null) NoMask([column], "IS NULL");
                return InView ? column.CopyOnly ?? column.Deny : null;
            }

            case Wrapped wrapped:
                return Use(wrapped.Inner, scope);

            case Node node:
            {
                ColumnName? read = null;
                foreach (var child in node.Children)
                {
                    var found = Use(child, scope);
                    read ??= found;
                }
                return read;
            }

            case Subquery subquery:
            {
                var columns = Query(subquery.Query, scope).Columns;
                NoMask(columns, "a subquery used as a value");
                return InView ? columns.Select(c => c.CopyOnly ?? c.Deny).FirstOrDefault(c => c is not null) : null;
            }

            case Exists test:
                Query(test.Query, scope, exists: true);
                return null;

            default:
                throw new Rejected("unsupported expression");
        }
    }

    // ---- column resolution ----

    /// <summary>A null column means the name is one of the query's own output names.</summary>
    private (Source? Source, Col? Column) Resolve(ColumnRef reference, Scope scope)
    {
        var name = reference.Parts[^1];
        var written = string.Join('.', reference.Parts);

        // A name written with its table is never an output name. Stored views write every column so, and often give
        // the output the same name.
        for (var level = InView && reference.Parts.Count > 1 ? null : scope; level is not null; level = level.Parent)
            if (level.Protected?.Any(p => Same(p, name)) == true)
                throw new Rejected($"'{written}' is also the name of a masked or free-text output, which cannot be used in an expression, filter or sort");

        var found = Find(reference, scope);
        if (found.Column is { } column)
        {
            if (column.Deny is { } deny && !InView)
                throw new Rejected($"column '{written}' is restricted (it comes from {deny.Table}.{deny.Column})");
            return found;
        }

        if (reference.Parts.Count == 1)
            for (var level = scope; level is not null; level = level.Parent)
                if (level.Aliases?.Any(a => Same(a, name)) == true)
                    return (null, null);

        throw new Rejected($"unknown column '{written}'");
    }

    private (Source? Source, Col? Column) Find(ColumnRef reference, Scope scope)
    {
        var name = reference.Parts[^1];
        var written = string.Join('.', reference.Parts);
        var qualifier = reference.Parts.Take(reference.Parts.Count - 1).ToList();

        for (var level = scope; level is not null; level = level.Parent)
        {
            var sources = qualifier.Count == 0 ? level.Sources : Matching(level.Sources, qualifier);
            if (sources.Count == 0) continue;
            if (qualifier.Count > 0 && sources.Count > 1) throw new Rejected($"'{written}' is ambiguous");

            var found = sources
                .SelectMany(s => s.Columns.Where(c => Same(c.Name, name)).Select(c => (Source: s, Column: c)))
                .ToList();
            if (found.Count > 1) throw new Rejected($"column '{written}' is ambiguous");
            if (found.Count == 1) return found[0];
            if (qualifier.Count > 0) break;
        }

        return (null, null);
    }

    /// <summary>Table names and aliases are case-sensitive on most Linux servers, so case must match.</summary>
    private static IReadOnlyList<Source> Matching(IReadOnlyList<Source> sources, IReadOnlyList<string> qualifier)
    {
        var loose = qualifier.Count switch
        {
            1 => sources.Where(s => Same(s.Exposed, qualifier[0])).ToList(),
            2 => sources.Where(s => s.Table is { } t && Same(t.Schema, qualifier[0]) && Same(t.Name, qualifier[1])).ToList(),
            _ => throw new Rejected("unsupported column reference"),
        };
        var exact = qualifier.Count == 1
            ? loose.Where(s => s.Exposed == qualifier[0])
            : loose.Where(s => s.Table!.Schema == qualifier[0] && s.Table.Name == qualifier[1]);
        if (exact.Count() != loose.Count)
            throw new Rejected($"write '{string.Join('.', qualifier)}' with the same case as in FROM");
        return loose;
    }

    private static void CheckDistinctName(Source source, IEnumerable<Source> others, Scope? outer)
    {
        foreach (var other in others)
            if (Same(source.Exposed, other.Exposed)
                && (source.Table is null || other.Table is null || source.Table.Equals(other.Table)))
                throw new Rejected($"'{source.Exposed}' is used twice in one FROM clause");

        for (var level = outer; level is not null; level = level.Parent)
            if (level.Sources.Any(o => Same(o.Exposed, source.Exposed) && o.Exposed != source.Exposed))
                throw new Rejected($"'{source.Exposed}' differs only by case from an outer alias");
    }

    // ---- FROM ----

    private Source From(TableRef reference, Scope? outer)
    {
        switch (reference)
        {
            case NamedTable named:
                return Named(named);
            case DerivedTable derived:
            {
                var result = Query(derived.Query, outer);
                return new Source(derived.As, null, Rename(result.Columns, derived.Columns), result.CatalogWidth);
            }
            default:
                throw new Rejected("unsupported kind of table source");
        }
    }

    private Source Named(NamedTable reference)
    {
        var (schema, name, alias) = (reference.Schema, reference.Name, reference.Alias);

        if (schema is null && _ctes.TryGetValue(name, out var cte))
        {
            if (cte.Name != name) throw new Rejected($"write '{cte.Name}' with the same case as its definition");
            return new Source(alias ?? name, null, cte.Result.Columns, cte.Result.CatalogWidth);
        }

        schema ??= viewSchema ?? defaultSchema
            ?? throw new Rejected($"write the database name before '{name}'");
        if (Words.SystemSchemas.Contains(schema)) throw new Rejected("system schemas are not allowed");

        var asked = new TableName(schema, name);
        var found = catalog.Find(asked);
        if (found is null || !found.Name.Equals(asked)) throw new Rejected($"unknown table or view '{asked}'");
        if (found.Name.Schema != schema || found.Name.Name != name)
            throw new Rejected($"write '{found.Name}' with exactly that case");
        if (!InView && policy.OrderShowsProtected(found))
            throw new Rejected($"'{found.Name}' cannot be queried: an index or partition key behind it is sorted by a "
                + "protected column, so the order of rows would show its values. `docent check` tells the operator which");

        return new Source(alias ?? name, alias is null ? found.Name : null, Columns(found), true);
    }

    private IReadOnlyList<Col> Columns(CatalogObject found)
    {
        if (found.Kind == ObjectKind.Synonym || found.BaseTables.Count == 0 || found.Columns.Count == 0)
            throw new Rejected($"'{found.Name}' cannot be fully resolved");

        var all = found.BaseTables.Append(found.Name).Distinct().ToList();
        foreach (var table in all)
        {
            if (Words.SystemSchemas.Contains(table.Schema)) throw new Rejected("system schemas are not allowed");
            if (policy.DenyTables.Contains(table)) throw new Rejected($"table '{table}' is restricted");
        }

        var isTable = found.Kind == ObjectKind.Table;
        if (isTable && (found.BaseTables.Count != 1 || !found.BaseTables[0].Equals(found.Name)))
            throw new Rejected($"'{found.Name}' cannot be fully resolved");

        // A column name outside ASCII can be equal to a plain name under the server's collation.
        if (found.Columns.Any(c => c.Length == 0 || c.Any(x => x is < ' ' or > '~') || c[^1] == ' '))
            throw new Rejected($"'{found.Name}' has a column name that cannot be matched with certainty");

        // Every view is read: it may call a stored function, or read what its base list does not show.
        var traced = isTable ? null : Trace(found);
        foreach (var table in all) Tables.Add(table);

        var deny = policy.DenyColumns.Where(c => c.Table.Equals(found.Name)).ToList();
        var mask = policy.MaskColumns.Where(c => c.Table.Equals(found.Name)).ToList();
        var text = policy.TextColumns.Where(c => c.Table.Equals(found.Name)).ToList();
        foreach (var rule in deny.Concat(mask).Concat(text))
            if (!found.Columns.Any(c => Same(c, rule.Column)))
                throw new Rejected($"the policy names a column that '{found.Name}' does not have; ask the administrator to fix it");

        return found.Columns.Select((column, i) =>
        {
            var from = traced?[i];
            var denied = deny.FirstOrDefault(c => Same(c.Column, column)) ?? from?.Deny;
            var masked = from?.Mask ?? mask.FirstOrDefault(c => Same(c.Column, column));
            var free = from?.Text ?? text.FirstOrDefault(c => Same(c.Column, column));
            var family = found.Families.Count == found.Columns.Count ? found.Families[i] : null;
            return (denied is null ? new Col(column, masked, Text: free) : new Col(column, Deny: denied))
                with { Family = family };
        }).ToList();
    }

    /// <summary>Reads the view's body to find which of its columns carry protected values.</summary>
    private IReadOnlyList<Col> Trace(CatalogObject view)
    {
        var refused = $"the definition of view '{view.Name}' could not be checked; query the tables instead";
        if (view.Definition is not { Length: <= 50_000 } definition) throw new Rejected(refused);
        if (traces.Done.TryGetValue(view.Name, out var done)) return done;
        if (!traces.Open.Add(view.Name) || traces.Open.Count > 16) throw new Rejected(refused);

        var binder = new Binder(policy, catalog, traces, defaultSchema, view.Name.Schema);
        // The definition is the SELECT itself, or the whole CREATE VIEW statement.
        var header = ViewHeader().Match(definition);
        var body = header.Success ? header.Groups["body"].Value : definition;
        IReadOnlyList<Col> outputs;
        try
        {
            outputs = binder.Statement(new Parser(Lexer.Read(body), view: true).Statement());
            if (header.Groups["columns"] is { Success: true } columns)
                outputs = Rename(outputs, columns.Value.Trim('`').Split("`,`"));
        }
        catch (Rejected)
        {
            // The reason could name things inside the view that the policy hides.
            throw new Rejected(refused);
        }

        // What was read must be what the server says the view reads and returns.
        if (!binder.Tables.All(t => view.BaseTables.Contains(t) || catalog.Find(t) is { Kind: ObjectKind.View })
            || !outputs.Select(o => o.Name ?? "").SequenceEqual(view.Columns, StringComparer.OrdinalIgnoreCase))
            throw new Rejected(refused);

        traces.Open.Remove(view.Name);
        // The view's own column types, not those of what it reads.
        if (view.Families.Count == outputs.Count)
            outputs = outputs.Select((c, i) => c with { Family = view.Families[i] }).ToList();
        return traces.Done[view.Name] = outputs;
    }

    private static IReadOnlyList<Col> Rename(IReadOnlyList<Col> columns, IReadOnlyList<string> names)
    {
        if (names.Count == 0) return columns;
        if (names.Count != columns.Count) throw new Rejected("the column list does not match the query");
        return columns.Select((c, i) => c with { Name = names[i] }).ToList();
    }
}
