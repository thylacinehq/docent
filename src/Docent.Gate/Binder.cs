using System.Globalization;
using System.Text;
using Docent.Core;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace Docent.Gate;

/// <summary>A column of a FROM source or a query result, with the rule that follows its value.</summary>
internal sealed record Col(string? Name, ColumnName? Mask = null, ColumnName? Deny = null, ColumnName? Text = null)
{
    /// <summary>The type family, when the value is known to have one.</summary>
    public string? Family { get; init; }

    /// <summary>The column whose rule lets this value be copied as it is, but not used.</summary>
    public ColumnName? CopyOnly => Mask ?? Text;
}

/// <summary>One thing in a FROM clause. Table is set only for a named object used without an alias.</summary>
internal sealed record Source(string Exposed, TableName? Table, IReadOnlyList<Col> Columns);

internal sealed record Scope(Scope? Parent, IReadOnlyList<Source> Sources);

/// <summary>
/// Walks a SELECT the way SQL Server binds names, so that every column reference is tied to a known
/// column. A masked or free-text value may only be copied as it is; any other use of it is rejected,
/// except that a masked column may be tested with IS [NOT] NULL.
///
/// With viewSchema set it instead reads a view's body. The DBA wrote it, so nothing done inside it is
/// refused; it only records which output columns carry a protected value. There Mask and Text mean
/// a plain copy of a masked or free-text column and Deny means a column the caller may not reference.
/// </summary>
internal sealed class Binder(Policy policy, ICatalog catalog, ViewTraces traces, string? viewSchema = null)
{
    private bool InView => viewSchema is not null;
    private readonly Dictionary<string, (string Name, IReadOnlyList<Col> Columns)> _ctes =
        new(StringComparer.OrdinalIgnoreCase);

    public HashSet<TSqlFragment> Seen { get; } = new(ReferenceEqualityComparer.Instance);
    public HashSet<TableName> Tables { get; } = [];
    /// <summary>The queries that group on a masked column, so their rows come in the order of hidden values.</summary>
    public HashSet<QuerySpecification> LabelGroups { get; } = new(ReferenceEqualityComparer.Instance);

    private static bool Same(string? a, string? b) =>
        string.Equals(a?.TrimEnd(), b?.TrimEnd(), StringComparison.OrdinalIgnoreCase);

    public IReadOnlyList<Col> Statement(SelectStatement select)
    {
        foreach (var hint in select.OptimizerHints)
        {
            if (hint.HintKind is not (OptimizerHintKind.Recompile or OptimizerHintKind.MaxRecursion))
                throw new Rejected($"query hint {hint.HintKind} is not allowed");
            if (hint is LiteralOptimizerHint { HintKind: OptimizerHintKind.MaxRecursion, Value: var limit }
                && (!int.TryParse(limit.Value, out var levels) || levels == 0))
                throw new Rejected("MAXRECURSION 0 removes the recursion limit and is not allowed");
        }

        if (select.WithCtesAndXmlNamespaces is { } with)
        {
            if (with.XmlNamespaces is not null || with.ChangeTrackingContext is not null)
                throw new Rejected("only common table expressions are allowed after WITH");
            foreach (var cte in with.CommonTableExpressions) Cte(cte);
        }

        return Query(select.QueryExpression, null);
    }

    private void Cte(CommonTableExpression cte)
    {
        var name = Name(cte.ExpressionName);
        if (_ctes.ContainsKey(name)) throw new Rejected($"'{name}' is defined twice");

        var members = new List<QueryExpression>();
        Flatten(cte.QueryExpression, members);
        var anchors = members.Where(m => !References(m, name)).ToList();
        var recursive = anchors.Count < members.Count;

        if (recursive)
        {
            if (anchors.Count == 0) throw new Rejected($"'{name}' refers to itself without a starting query");
            var start = Rename(Query(anchors[0], null), cte.Columns);
            Unrestricted(start);
            _ctes[name] = (name, start);
        }

        var columns = Rename(Query(cte.QueryExpression, null), cte.Columns);
        if (recursive) Unrestricted(columns);
        CheckMaskedNames(columns);
        _ctes[name] = (name, columns);
    }

    /// <summary>A recursive query can move values between columns, so it may carry none that are protected.</summary>
    private static void Unrestricted(IEnumerable<Col> columns)
    {
        if (columns.Any(c => c.CopyOnly is not null || c.Deny is not null))
            throw new Rejected("masked, free-text or restricted columns cannot be used in a recursive query");
    }

    private static void Flatten(QueryExpression query, List<QueryExpression> members)
    {
        switch (query)
        {
            case BinaryQueryExpression b:
                Flatten(b.FirstQueryExpression, members);
                Flatten(b.SecondQueryExpression, members);
                break;
            case QueryParenthesisExpression p:
                Flatten(p.QueryExpression, members);
                break;
            default:
                members.Add(query);
                break;
        }
    }

    private static bool References(TSqlFragment fragment, string name)
    {
        var finder = new SelfReference(name);
        fragment.Accept(finder);
        return finder.Found;
    }

    private sealed class SelfReference(string name) : TSqlFragmentVisitor
    {
        public bool Found { get; private set; }

        public override void Visit(NamedTableReference node)
        {
            if (node.SchemaObject is { SchemaIdentifier: null, DatabaseIdentifier: null, ServerIdentifier: null }
                && Same(node.SchemaObject.BaseIdentifier.Value, name))
                Found = true;
        }
    }

    // ---- queries ----

    private IReadOnlyList<Col> Query(QueryExpression query, Scope? outer, bool exists = false, bool xml = false)
    {
        if (query.ForClause is not null && !InView)
        {
            if (!xml || query.ForClause is not XmlForClause forXml
                || forXml.Options.Any(o => o.OptionKind is not (XmlForClauseOptions.Path or XmlForClauseOptions.Type
                    or XmlForClauseOptions.Root)))
                throw new Rejected("FOR XML and FOR JSON are not allowed, except FOR XML PATH in a subquery");
        }

        switch (query)
        {
            case QuerySpecification spec:
                return Specification(spec, outer, exists);

            case QueryParenthesisExpression parenthesis:
            {
                var inner = Query(parenthesis.QueryExpression, outer, exists);
                Tail(parenthesis, inner, outer, null);
                if (query.ForClause is not null) NoMask(inner, "FOR XML");
                return inner;
            }

            case BinaryQueryExpression binary:
            {
                // EXISTS may ignore a select list, but set operators compare it, so no exemption here.
                var left = Query(binary.FirstQueryExpression, outer);
                var right = Query(binary.SecondQueryExpression, outer);
                if (left.Count != right.Count) throw new Rejected("set operands have different column counts");
                if (!(binary.BinaryQueryExpressionType == BinaryQueryExpressionType.Union && binary.All))
                {
                    // These compare rows, which answers questions about the hidden value.
                    NoMask(left, "UNION, EXCEPT or INTERSECT without ALL");
                    NoMask(right, "UNION, EXCEPT or INTERSECT without ALL");
                }
                else if (!InView && policy.AllowGroupByMasked && left.Where((c, i) => c.Mask != right[i].Mask).Any())
                {
                    // Equal values get equal labels, so a typed-in guess must not share a masked column.
                    throw new Rejected("with allow_group_by_masked, UNION ALL cannot mix a masked column with other values");
                }
                // The server converts every part to one type. A protected value converted to another kind
                // gets past the masker, and whether the conversion fails can depend on it.
                if (!InView && left.Where((c, i) => (c.CopyOnly ?? right[i].CopyOnly) is not null
                        && (c.Family is null || c.Family != right[i].Family)).Any())
                    throw new Rejected("UNION ALL can put a masked or free-text column only with columns or quoted "
                        + "text of the same type; keep it in its own query");
                // Rows that tie in a sort over a union can come in the order of their values, so also one that is
                // hidden against one the caller typed.
                traces.ProtectedUnion |= left.Concat(right).Any(c => c.CopyOnly is not null || c.Deny is not null);
                // Mask and Text are both kept: the output is masked, and the text rules still apply.
                var merged = left.Select((c, i) =>
                    new Col(c.Name, c.Mask ?? right[i].Mask, c.Deny ?? right[i].Deny, c.Text ?? right[i].Text)
                    {
                        Family = c.Family == right[i].Family ? c.Family : null,
                    }).ToList();
                Tail(binary, merged, outer, null);
                if (query.ForClause is not null) NoMask(merged, "FOR XML");
                return merged;
            }

            default:
                throw new Rejected("unsupported kind of query");
        }
    }

    private IReadOnlyList<Col> Specification(QuerySpecification spec, Scope? outer, bool exists)
    {
        Seen.Add(spec);
        if (spec.WindowClause is not null) throw new Rejected("the WINDOW clause is not supported");

        var sources = new List<Source>();
        foreach (var reference in spec.FromClause?.TableReferences ?? [])
            sources.AddRange(From(reference, outer));
        CheckDistinctNames(sources, outer);
        var scope = new Scope(outer, sources);

        Expression(spec.TopRowFilter, scope);
        Expression(spec.WhereClause, scope);
        var grouped = GroupBy(spec.GroupByClause, scope, exists);
        Expression(spec.HavingClause, scope);

        var outputs = new List<Col>();
        var copied = new List<(Source Source, Col Column)>();
        var distinct = spec.UniqueRowFilter == UniqueRowFilter.Distinct;
        foreach (var element in spec.SelectElements)
        {
            switch (element)
            {
                case SelectStarExpression star:
                    Star(star, sources, outputs, copied, unread: exists && !distinct);
                    break;
                case SelectScalarExpression scalar:
                    outputs.Add(Projection(scalar, scope, copied));
                    break;
                default:
                    throw new Rejected("variable assignment is not allowed");
            }
        }

        foreach (var (source, column) in grouped)
            if (!copied.Any(c => ReferenceEquals(c.Source, source) && ReferenceEquals(c.Column, column)))
                throw new Rejected($"masked column {column.Mask!.Table}.{column.Mask.Column} can be in GROUP BY only if it is also selected");

        if (grouped.Count > 0) LabelGroups.Add(spec);

        // Also inside EXISTS: DISTINCT compares rows, and OFFSET then tells how many differed.
        if (distinct) NoMask(outputs, "SELECT DISTINCT");
        Tail(spec, outputs, outer, scope);
        if (spec.ForClause is not null) NoMask(outputs, "FOR XML");
        return outputs;
    }

    /// <summary>Returns the masked columns grouped on, which the policy switch may allow.</summary>
    private List<(Source Source, Col Column)> GroupBy(GroupByClause? clause, Scope scope, bool exists)
    {
        var grouped = new List<(Source, Col)>();
        if (clause is null) return grouped;

        foreach (var grouping in clause.GroupingSpecifications)
        {
            if (!InView && policy.AllowGroupByMasked && !exists
                && grouping is ExpressionGroupingSpecification
                {
                    Expression: ColumnReferenceExpression { ColumnType: ColumnType.Regular, Collation: null } reference,
                })
            {
                var (source, column) = Resolve(reference, scope);
                if (column.Text is not null) NoMask([column], "GROUP BY");
                if (column.Mask is not null)
                {
                    if (!scope.Sources.Any(s => ReferenceEquals(s, source)))
                        NoMask([column], "GROUP BY of a subquery");
                    grouped.Add((source, column));
                }
                continue;
            }

            Expression(grouping, scope);
        }

        return grouped;
    }

    /// <summary>ORDER BY and OFFSET. Without a scope (set operations) only output columns can be named.</summary>
    private void Tail(QueryExpression query, IReadOnlyList<Col> outputs, Scope? outer, Scope? scope)
    {
        Expression(query.OffsetClause, scope ?? new Scope(outer, []));
        if (query.OrderByClause is not { } order) return;

        if (outputs.Any(o => o.CopyOnly is not null) && outputs.Any(o => o.Name is { } n && !n.All(char.IsAscii)))
            throw new Rejected("use plain ASCII column aliases when sorting a result with masked or free-text columns");

        foreach (var element in order.OrderByElements)
        {
            // The server may see through parentheses and unary plus to an alias or a position.
            var expression = Unwrap(element.Expression);
            if (expression is IntegerLiteral literal)
            {
                if (!int.TryParse(literal.Value, out var position) || position < 1 || position > outputs.Count)
                    throw new Rejected("ORDER BY position is out of range");
                NoMask([outputs[position - 1]], "ORDER BY");
                continue;
            }

            // With COLLATE the server binds the name to a source column, not to an output alias.
            if (expression is ColumnReferenceExpression { ColumnType: ColumnType.Regular, Collation: null } column
                && column.MultiPartIdentifier?.Identifiers is [var only])
            {
                var named = outputs.Where(o => Same(o.Name, only.Value)).ToList();
                // A case-sensitive server does the same when the alias differs by case.
                if (named.Count > 0
                    && (named.All(o => Exactly(o.Name, only.Value)) || !Protects(scope, only.Value)))
                {
                    NoMask(named, "ORDER BY");
                    Seen.Add(column);
                    continue;
                }
            }

            var names = new BareNames();
            expression.Accept(names);
            NoMask(outputs.Where(o => names.Found.Any(n => Same(n, o.Name))), "ORDER BY");
            Expression(expression, scope ?? new Scope(outer, []));
        }
    }

    private static ScalarExpression Unwrap(ScalarExpression expression) => expression switch
    {
        ParenthesisExpression { Collation: null } p => Unwrap(p.Expression),
        UnaryExpression { UnaryExpressionType: UnaryExpressionType.Positive } u => Unwrap(u.Expression),
        // The server folds - -2 into position 2.
        UnaryExpression { UnaryExpressionType: UnaryExpressionType.Negative } u
            when Unwrap(u.Expression) is IntegerLiteral literal => literal,
        _ => expression,
    };

    private sealed class BareNames : TSqlFragmentVisitor
    {
        public List<string> Found { get; } = [];

        public override void Visit(ColumnReferenceExpression node)
        {
            if (node.MultiPartIdentifier?.Identifiers is [var only]) Found.Add(only.Value);
        }
    }

    private Col Projection(SelectScalarExpression scalar, Scope scope, List<(Source, Col)> copied)
    {
        var alias = scalar.ColumnName?.Value;
        if (scalar.Expression is ColumnReferenceExpression { ColumnType: ColumnType.Regular, Collation: null } column)
        {
            var (source, found) = Resolve(column, scope);
            copied.Add((source, found));
            return found with { Name = alias ?? column.MultiPartIdentifier.Identifiers[^1].Value };
        }

        return new Col(alias, Deny: Expression(scalar.Expression, scope))
        {
            Family = scalar.Expression is StringLiteral { Collation: null } ? "text" : null,
        };
    }

    /// <summary>SQL Server's own limit for one select list.</summary>
    private const int MaxColumns = 4096;
    /// <summary>Repeated * over earlier CTEs doubles the columns each time and can exhaust memory.</summary>
    private const int MaxExpanded = 100_000;

    private void Star(SelectStarExpression star, List<Source> sources, List<Col> outputs,
        List<(Source, Col)> copied, bool unread)
    {
        IReadOnlyList<Source> picked = sources;
        if (star.Qualifier is { } qualifier)
        {
            picked = Matching(sources, qualifier.Identifiers);
            if (picked.Count != 1) throw new Rejected("the table before .* is unknown or ambiguous");
        }
        else if (sources.Count == 0)
        {
            throw new Rejected("SELECT * needs a FROM clause");
        }

        foreach (var source in picked)
        foreach (var column in source.Columns)
        {
            // EXISTS never reads its select list, unless DISTINCT compares it.
            if (column.Deny is not null && !unread && !InView)
                throw new Rejected($"* includes the restricted column {column.Deny.Table}.{column.Deny.Column}; list the columns you need");
            if (outputs.Count >= MaxColumns || ++traces.Expanded > MaxExpanded)
                throw new Rejected("* expands to too many columns; list the columns you need");
            outputs.Add(column with { Deny = InView ? column.Deny : null });
            copied.Add((source, column));
        }
    }

    private void NoMask(IEnumerable<Col> columns, string where)
    {
        if (InView || columns.FirstOrDefault(c => c.CopyOnly is not null) is not { CopyOnly: { } rule } column) return;
        var kind = column.Mask is null ? "free-text" : "masked";
        throw new Rejected($"{kind} column {rule.Table}.{rule.Column} cannot be used in {where}");
    }

    // ---- expressions ----

    /// <summary>In a view, returns a protected column the value is computed from, if any.</summary>
    private ColumnName? Expression(TSqlFragment? fragment, Scope scope)
    {
        var visitor = new Expressions(this, scope);
        fragment?.Accept(visitor);
        return visitor.Protected;
    }

    /// <summary>Every value reached from here is used, not just copied, so masked values are rejected.</summary>
    private sealed class Expressions(Binder binder, Scope scope) : TSqlFragmentVisitor
    {
        public ColumnName? Protected { get; private set; }

        private void Read(IEnumerable<Col> columns)
        {
            if (binder.InView) Protected ??= columns.Select(c => c.CopyOnly ?? c.Deny).FirstOrDefault(c => c is not null);
        }

        public override void ExplicitVisit(ColumnReferenceExpression node)
        {
            if (node.ColumnType != ColumnType.Regular) throw new Rejected("* and pseudo-columns are not allowed here");
            var (_, column) = binder.Resolve(node, scope);
            binder.NoMask([column], "an expression, filter, join, grouping or sort");
            Read([column]);
        }

        /// <summary>Whether a masked column is empty may be asked, but only of the column itself.</summary>
        public override void ExplicitVisit(BooleanIsNullExpression node)
        {
            if (node.Expression is not ColumnReferenceExpression { ColumnType: ColumnType.Regular, Collation: null } reference)
            {
                node.AcceptChildren(this);
                return;
            }

            var (_, column) = binder.Resolve(reference, scope);
            if (column.Text is not null) binder.NoMask([column], "IS NULL");
            Read([column]);
        }

        public override void ExplicitVisit(IdentifierLiteral node) =>
            throw new Rejected($"unexpected word '{node.Value}'");

        public override void ExplicitVisit(ScalarSubquery node)
        {
            var columns = binder.Query(node.QueryExpression, scope, xml: true);
            binder.NoMask(columns, "a subquery used as a value");
            Read(columns);
        }

        public override void ExplicitVisit(ExistsPredicate node) =>
            binder.Query(node.Subquery.QueryExpression, scope, exists: true);

        private static readonly HashSet<string> JoinPaths =
            new(StringComparer.Ordinal) { ".", "text()[1]", "./text()[1]", "(./text())[1]" };

        public override void ExplicitVisit(ParameterlessCall node)
        {
            if (node.ParameterlessCallType != ParameterlessCallType.CurrentTimestamp && !binder.InView)
                throw new Rejected($"{node.ParameterlessCallType} is not allowed");
        }

        public override void ExplicitVisit(FunctionCall node)
        {
            binder.Seen.Add(node);
            var name = node.FunctionName.Value;
            var parameters = node.Parameters.AsEnumerable();

            if (binder.InView && node.CallTarget is MultiPartIdentifierCallTarget { MultiPartIdentifier.Identifiers: [var owner] })
            {
                // schema.function(). Anything else in front of the dot could be a column, read unseen.
                if (XmlMethods.Contains(name) || !binder.IsSchema(owner.Value))
                    throw new Rejected($"method '{name}' is not understood");
            }
            else if (node.CallTarget is not null)
            {
                // Only the string-joining idiom: (SELECT ... FOR XML PATH(''), TYPE).value('.', '...')
                if (name != "value"
                    || node.CallTarget is not ExpressionCallTarget { Expression: ScalarSubquery { QueryExpression.ForClause: XmlForClause } target }
                    // The path is XQuery, where sql:column() reads columns this gate cannot see.
                    || node.Parameters is not [StringLiteral path, StringLiteral]
                    || !JoinPaths.Contains(path.Value))
                    throw new Rejected($"function or method '{name}' is not allowed");
                target.Accept(this);
                return;
            }

            // A view's functions are the DBA's choice; their arguments are still traced.
            if (!binder.InView && !Allowlists.Functions.Contains(name))
                throw new Rejected($"function '{name}' is not allowed");

            if (Same(name, "REPLICATE") || Same(name, "SPACE")) binder.CheckSize(name, node.Parameters);

            if (Allowlists.DatePartFunctions.Contains(name))
            {
                // The parser gives a date part its own node; it is a keyword, not a column.
                if (node.Parameters is not [IdentifierLiteral { QuoteType: QuoteType.NotQuoted } part, ..]
                    || !Allowlists.DateParts.Contains(part.Value))
                    throw new Rejected($"{name} needs a date part such as day or month");
                parameters = parameters.Skip(1);
            }

            if (node.Parameters is [ColumnReferenceExpression { ColumnType: ColumnType.Wildcard } wildcard])
            {
                if (!Same(name, "COUNT") && !Same(name, "COUNT_BIG")) throw new Rejected($"{name}(*) is not allowed");
                binder.Seen.Add(wildcard);
                parameters = [];
            }

            foreach (var parameter in parameters) parameter.Accept(this);
            node.OverClause?.Accept(this);
            node.WithinGroupClause?.Accept(this);
        }
    }

    private static readonly HashSet<string> XmlMethods =
        new(["value", "query", "exist", "nodes", "modify"], StringComparer.OrdinalIgnoreCase);

    private bool IsSchema(string name) => catalog.All.Any(o => Same(o.Name.Schema, name));

    private const int MaxRepeat = 1000;

    /// <summary>One call could otherwise build gigabytes on the server.</summary>
    private void CheckSize(string name, IList<ScalarExpression> parameters)
    {
        if (InView) return;
        var count = parameters.LastOrDefault();
        // The padding idiom REPLICATE('0', 6 - LEN(x)) can be no longer than 6.
        if (count is BinaryExpression
            {
                BinaryExpressionType: BinaryExpressionType.Subtract,
                SecondExpression: FunctionCall { CallTarget: null } length,
            } difference
            && (Same(length.FunctionName.Value, "LEN") || Same(length.FunctionName.Value, "DATALENGTH")))
            count = difference.FirstExpression;

        if (count is not IntegerLiteral literal || !int.TryParse(literal.Value, out var size) || size > MaxRepeat
            || (Same(name, "REPLICATE") && parameters is not [StringLiteral { Value.Length: <= 100 }, _]))
            throw new Rejected($"{name} needs a short literal text and a literal count up to {MaxRepeat}");
    }

    // ---- column resolution ----

    private (Source Source, Col Column) Resolve(ColumnReferenceExpression reference, Scope scope)
    {
        Seen.Add(reference);
        var parts = reference.MultiPartIdentifier?.Identifiers;
        if (parts is null || parts.Count is < 1 or > 3) throw new Rejected("unsupported column reference");
        var name = parts[^1].Value;
        var qualifier = parts.Take(parts.Count - 1).ToList();
        var written = string.Join('.', parts.Select(p => p.Value));
        var ascii = parts.All(p => Ascii.IsValid(p.Value));

        for (var level = scope; level is not null; level = level.Parent)
        {
            var sources = qualifier.Count == 0 ? level.Sources : Matching(level.Sources, qualifier);
            if (sources.Count == 0)
            {
                NotSkipped(level, name, written);
                continue;
            }
            if (qualifier.Count > 0 && sources.Count > 1) throw new Rejected($"'{written}' is ambiguous");

            var found = sources
                .SelectMany(s => s.Columns.Where(c => Same(c.Name, name)).Select(c => (Source: s, Column: c)))
                .ToList();
            if (found.Count > 1) throw new Rejected($"column '{written}' is ambiguous");
            if (found.Count == 1)
            {
                if (found[0].Column.Deny is { } deny && !InView)
                    throw new Rejected($"column '{written}' is restricted (it comes from {deny.Table}.{deny.Column})");

                // Collations may treat unusual characters as absent or equal to plain ones, so such a
                // name must be exactly a column of this query, or of an outer one named by a plain alias.
                if (!ascii && (!Exactly(found[0].Column.Name, name)
                        || (level != scope && !(qualifier.Count > 0 && qualifier.All(q => Ascii.IsValid(q.Value))))))
                    throw new Rejected($"'{written}' cannot be matched with certainty; qualify it and copy the column name exactly");

                // On a case-sensitive server this may not match here, and bind further out instead.
                if (!Exactly(found[0].Column.Name, name) && Protects(level.Parent, name))
                    throw new Rejected($"write '{written}' with the same case as the column");
                return found[0];
            }
            if (qualifier.Count > 0) break;
            NotSkipped(level, name, written);
        }

        throw new Rejected($"unknown column '{written}'");
    }

    private static bool Exactly(string? a, string? b) =>
        string.Equals(a?.TrimEnd(), b?.TrimEnd(), StringComparison.Ordinal);

    /// <summary>A column stored with unusual characters may be what the server binds a plain name to.</summary>
    private static void NotSkipped(Scope level, string name, string written)
    {
        const CompareOptions loose = CompareOptions.IgnoreCase | CompareOptions.IgnoreWidth
                                     | CompareOptions.IgnoreKanaType | CompareOptions.IgnoreNonSpace;
        if (level.Sources.SelectMany(s => s.Columns).Any(c => c.Name is { } other && !Ascii.IsValid(other)
                && CultureInfo.InvariantCulture.CompareInfo.Compare(other.TrimEnd(), name.TrimEnd(), loose) == 0))
            throw new Rejected($"'{written}' cannot be matched with certainty; qualify it with its table");
    }

    /// <summary>Whether this or an outer query has a protected column of this name, ignoring case.</summary>
    private static bool Protects(Scope? scope, string name)
    {
        for (var level = scope; level is not null; level = level.Parent)
            if (level.Sources.SelectMany(s => s.Columns)
                .Any(c => (c.CopyOnly is not null || c.Deny is not null) && Same(c.Name, name)))
                return true;
        return false;
    }

    private static IReadOnlyList<Source> Matching(IReadOnlyList<Source> sources, IList<Identifier> qualifier) =>
        qualifier.Count switch
        {
            1 => sources.Where(s => Same(s.Exposed, qualifier[0].Value)).ToList(),
            2 => sources.Where(s => s.Table is { } t && Same(t.Schema, qualifier[0].Value)
                                    && Same(t.Name, qualifier[1].Value)).ToList(),
            _ => throw new Rejected("database and server names are not allowed"),
        };

    /// <param name="split">
    /// At a join, where the right side starts: each side already compared its own names, so only pairs
    /// across the two are left. Without this a long chain of joins costs the cube of its length.
    /// </param>
    private static void CheckDistinctNames(List<Source> sources, Scope? outer, int? split = null)
    {
        for (var i = 0; i < sources.Count; i++)
        {
            var a = sources[i];
            var from = split is not { } s ? i + 1 : i < s ? s : sources.Count;
            for (var j = from; j < sources.Count; j++)
            {
                var b = sources[j];
                if (Same(a.Exposed, b.Exposed) && (a.Table is null || b.Table is null || a.Table.Equals(b.Table)))
                    throw new Rejected($"'{a.Exposed}' is used twice in one FROM clause");
            }

            // On a case-sensitive server, names that differ only by case are different names.
            for (var level = outer; level is not null; level = level.Parent)
                if (level.Sources.Any(o => Same(o.Exposed, a.Exposed) && o.Exposed != a.Exposed))
                    throw new Rejected($"'{a.Exposed}' differs only by case from an outer alias");
        }
    }

    // ---- FROM ----

    private IReadOnlyList<Source> From(TableReference reference, Scope? outer)
    {
        switch (reference)
        {
            case NamedTableReference named:
                return [Named(named)];

            case QueryDerivedTable derived:
            {
                var alias = Name(derived.Alias);
                var columns = Rename(Query(derived.QueryExpression, outer), derived.Columns);
                CheckMaskedNames(columns);
                return [new Source(alias, null, columns)];
            }

            case InlineDerivedTable inline:
            {
                var scope = new Scope(outer, []);
                var read = new ColumnName?[inline.Columns.Count];
                foreach (var row in inline.RowValues)
                {
                    if (row.ColumnValues.Count != inline.Columns.Count) throw new Rejected("VALUES column count mismatch");
                    for (var i = 0; i < read.Length; i++) read[i] ??= Expression(row.ColumnValues[i], scope);
                }
                return [new Source(Name(inline.Alias), null, inline.Columns.Select((c, i) => new Col(Name(c), Deny: read[i])).ToList())];
            }

            case QualifiedJoin join:
            {
                if (join.JoinHint == JoinHint.Remote) throw new Rejected("the REMOTE join hint is not allowed");
                var first = From(join.FirstTableReference, outer);
                var sources = first.Concat(From(join.SecondTableReference, outer)).ToList();
                CheckDistinctNames(sources, outer, first.Count);
                Expression(join.SearchCondition, new Scope(outer, sources));
                return sources;
            }

            case UnqualifiedJoin join:
            {
                var left = From(join.FirstTableReference, outer);
                var apply = join.UnqualifiedJoinType is UnqualifiedJoinType.CrossApply or UnqualifiedJoinType.OuterApply;
                var right = From(join.SecondTableReference, apply ? new Scope(outer, left) : outer);
                var sources = left.Concat(right).ToList();
                CheckDistinctNames(sources, outer, left.Count);
                return sources;
            }

            case JoinParenthesisTableReference parenthesis:
                return From(parenthesis.Join, outer);

            case GlobalFunctionTableReference function:
                return [Split(function.Name.Value, function.Parameters, function.Alias, 0, outer)];

            case SchemaObjectFunctionTableReference { SchemaObject: { SchemaIdentifier: null, DatabaseIdentifier: null, ServerIdentifier: null } } function:
                return [Split(function.SchemaObject.BaseIdentifier.Value, function.Parameters, function.Alias, function.Columns.Count, outer)];

            case PivotedTableReference pivot:
                return [Pivot(pivot, outer)];

            case UnpivotedTableReference unpivot:
                return [Unpivot(unpivot, outer)];

            default:
                throw new Rejected("unsupported kind of table source");
        }
    }

    private Source Split(string name, IList<ScalarExpression> parameters, Identifier? alias, int columnAliases, Scope? outer)
    {
        if (!Same(name, "STRING_SPLIT") || columnAliases > 0 || parameters.Count is < 2 or > 3)
            throw new Rejected($"table function '{name}' is not allowed");
        // The third argument decides how many columns come back, so it must be readable here.
        var ordinal = parameters.Count == 3
            ? parameters[2] switch
            {
                NullLiteral => false,
                IntegerLiteral { Value: "0" } => false,
                IntegerLiteral { Value: "1" } => true,
                _ => throw new Rejected("the third argument of STRING_SPLIT must be 0 or 1"),
            }
            : false;
        var scope = new Scope(outer, []);
        ColumnName? read = null;
        foreach (var parameter in parameters) read ??= Expression(parameter, scope);
        List<Col> columns = [new("value", Deny: read)];
        if (ordinal) columns.Add(new("ordinal"));
        return new Source(alias is null ? name : Name(alias), null, columns);
    }

    private IReadOnlyList<Col> PivotInput(TableReference input, Scope? outer)
    {
        var sources = From(input, outer);
        if (sources is not [var source]) throw new Rejected("PIVOT needs a single table or subquery");
        // PIVOT groups by, and passes on, every column it is not told about.
        if (source.Columns.Any(c => c.CopyOnly is not null || c.Deny is not null))
            throw new Rejected("PIVOT over masked, free-text or restricted columns is not allowed; select the columns you need first");
        return source.Columns;
    }

    private void PivotColumn(ColumnReferenceExpression column, IReadOnlyList<Col> input)
    {
        Seen.Add(column);
        if (column.MultiPartIdentifier?.Identifiers is not [.., var last]
            || !input.Any(c => Same(c.Name, last.Value)))
            throw new Rejected("unknown column in PIVOT");
    }

    private Source Pivot(PivotedTableReference pivot, Scope? outer)
    {
        var input = PivotInput(pivot.TableReference, outer);
        if (pivot.AggregateFunctionIdentifier?.Identifiers is not [var aggregate]
            || !Allowlists.Aggregates.Contains(aggregate.Value))
            throw new Rejected("this PIVOT aggregate is not allowed");

        foreach (var column in pivot.ValueColumns) PivotColumn(column, input);
        PivotColumn(pivot.PivotColumn, input);

        var used = pivot.ValueColumns.Append(pivot.PivotColumn)
            .Select(c => c.MultiPartIdentifier.Identifiers[^1].Value).ToList();
        var columns = input.Where(c => !used.Any(u => Same(u, c.Name)))
            .Concat(pivot.InColumns.Select(c => new Col(Name(c)))).ToList();
        return new Source(Name(pivot.Alias), null, columns);
    }

    private Source Unpivot(UnpivotedTableReference unpivot, Scope? outer)
    {
        var input = PivotInput(unpivot.TableReference, outer);
        foreach (var column in unpivot.InColumns) PivotColumn(column, input);
        var used = unpivot.InColumns.Select(c => c.MultiPartIdentifier.Identifiers[^1].Value).ToList();
        var columns = input.Where(c => !used.Any(u => Same(u, c.Name)))
            .Append(new Col(Name(unpivot.ValueColumn)))
            .Append(new Col(Name(unpivot.PivotColumn))).ToList();
        return new Source(Name(unpivot.Alias), null, columns);
    }

    // ---- named objects ----

    private Source Named(NamedTableReference reference)
    {
        Seen.Add(reference);
        if (reference.TableSampleClause is not null || reference.TemporalClause is not null)
            throw new Rejected("TABLESAMPLE and FOR SYSTEM_TIME are not supported");
        foreach (var hint in reference.TableHints)
        {
            if (InView) break;
            if (hint.HintKind is not (TableHintKind.NoLock or TableHintKind.ReadUncommitted))
                throw new Rejected($"table hint {hint.HintKind} is not allowed");
            if (!policy.AllowNoLock)
                throw new Rejected("NOLOCK is not allowed; remove the hint, or the administrator can set allow_nolock: true");
        }

        var written = reference.SchemaObject;
        if (written.ServerIdentifier is not null || written.DatabaseIdentifier is not null)
            throw new Rejected("database and linked-server names are not allowed");
        var name = written.BaseIdentifier.Value;
        var schema = written.SchemaIdentifier?.Value;
        var alias = reference.Alias is null ? null : Name(reference.Alias);

        if (schema is null && _ctes.TryGetValue(name, out var cte))
        {
            if (cte.Name != name) throw new Rejected($"write '{cte.Name}' with the same case as its definition");
            return new Source(alias ?? name, null, cte.Columns);
        }

        if (name.StartsWith('#'))
            throw new Rejected("temporary tables are not available; use a common table expression (WITH name AS (SELECT ...))");

        if (schema is null && viewSchema is not null)
        {
            // Inside a view a bare name means the view's own schema first, then dbo.
            schema = catalog.Find(new TableName(viewSchema, name)) is null ? "dbo" : viewSchema;
        }

        if (schema is null)
        {
            // The login's default schema is not known here, so a bare name must be unique and in dbo.
            var candidates = catalog.All.Where(o => Same(o.Name.Name, name)).ToList();
            if (candidates.Count == 0) throw new Rejected($"unknown table or view '{name}'");
            if (candidates.Count > 1 || !Same(candidates[0].Name.Schema, "dbo"))
                throw new Rejected($"write the schema name before '{name}'");
            schema = candidates[0].Name.Schema;
        }

        var asked = new TableName(schema, name);
        var found = catalog.Find(asked);
        if (found is null || !found.Name.Equals(asked)) throw new Rejected($"unknown table or view '{asked}'");

        if (!InView && policy.OrderShowsProtected(found))
            throw new Rejected($"'{found.Name}' cannot be queried: an index behind it is sorted by a protected column, "
                + "so the order of rows would show its values. `docent check` tells the operator which");

        var columns = Columns(found);
        return new Source(alias ?? name, alias is null ? found.Name : null, columns);
    }

    private IReadOnlyList<Col> Columns(CatalogObject found)
    {
        var bases = found.BaseTables;
        if (bases.Count == 0 || found.Columns.Count == 0) throw new Rejected($"'{found.Name}' cannot be fully resolved");

        var all = bases.Append(found.Name).Distinct().ToList();
        foreach (var table in all)
        {
            if (Same(table.Schema, "sys") || Same(table.Schema, "INFORMATION_SCHEMA"))
                throw new Rejected("system schemas are not allowed");
            if (policy.DenyTables.Contains(table)) throw new Rejected($"table '{table}' is restricted");
        }

        var isTable = found.Kind == ObjectKind.Table;
        if (isTable && (bases.Count != 1 || !bases[0].Equals(found.Name)))
            throw new Rejected($"'{found.Name}' cannot be fully resolved");

        // A synonym for one table has that table's columns, so its column rules carry over by name.
        TableName? target = null;
        // It could instead point at a view with the same column names, so such a view rules that out.
        bool SameShape(CatalogObject o) => o.Columns.SequenceEqual(found.Columns, StringComparer.OrdinalIgnoreCase);
        if (found.Kind == ObjectKind.Synonym && bases.Count == 1
            && catalog.Find(bases[0]) is { Kind: ObjectKind.Table } behind && SameShape(behind)
            && !catalog.All.Any(o => o.Kind == ObjectKind.View && o.BaseTables.SequenceEqual(bases) && SameShape(o)))
            target = bases[0];

        bool Own(TableName t) => t.Equals(found.Name) || t.Equals(target);

        IReadOnlyList<Col>? traced = null;
        if (!isTable)
        {
            // Does anything behind this object carry a column rule, or could it sit on a protected view?
            var ruled = policy.DenyColumns.Concat(policy.MaskColumns).Concat(policy.TextColumns).ToList();
            var readsRuled = ruled
                .Any(c => !Own(c.Table) && bases.Contains(c.Table));
            var protectedViews = policy.DenyTables
                .Concat(ruled.Select(c => c.Table))
                .Where(t => !Own(t));
            var mayStack = protectedViews.Any(view =>
                catalog.Find(view) is { Kind: not ObjectKind.Table } other && other.BaseTables.Count > 0
                && other.BaseTables.All(bases.Contains));

            if (readsRuled || mayStack) traced = Trace(found);
        }

        foreach (var table in all) Tables.Add(table);

        var deny = policy.DenyColumns.Where(c => Own(c.Table)).ToList();
        var mask = policy.MaskColumns.Where(c => Own(c.Table)).ToList();
        var text = policy.TextColumns.Where(c => Own(c.Table)).ToList();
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
        var refused = $"'{view.Name}' reads a table with restricted or masked columns and its definition "
                      + "could not be checked; query the tables instead";
        if (view.Kind != ObjectKind.View || view.Definition is null) throw new Rejected(refused);
        if (traces.Done.TryGetValue(view.Name, out var done)) return done;
        if (!traces.Open.Add(view.Name) || traces.Open.Count > 16) throw new Rejected(refused);

        var columns = ViewBody.Read(view, out var body, out var names);
        var binder = new Binder(policy, catalog, traces, view.Name.Schema);
        if (columns)
        {
            var outputs = binder.Statement(body!);
            if (names!.Count > 0) outputs = Rename(outputs, names);
            var coverage = new Coverage(binder.Seen);
            body!.Accept(coverage);

            // What was read must be what the server says the view reads and returns.
            if (coverage.Missed is null && binder.Tables.All(t => view.BaseTables.Contains(t) || IsView(t))
                && outputs.Select(o => o.Name?.TrimEnd() ?? "")
                    .SequenceEqual(view.Columns.Select(c => c.TrimEnd()), StringComparer.OrdinalIgnoreCase))
            {
                traces.Open.Remove(view.Name);
                return traces.Done[view.Name] = outputs;
            }
        }

        throw new Rejected(refused);
    }

    private bool IsView(TableName name) => catalog.Find(name) is { Kind: not ObjectKind.Table };

    // ---- names ----

    private static string Name(Identifier? identifier)
    {
        if (identifier is null) throw new Rejected("a table alias is required");
        CheckName(identifier.Value);
        return identifier.Value;
    }

    /// <summary>
    /// Server collations can treat accented, full-width or space-padded names as equal. Names the
    /// query makes up are kept plain so that this binder and the server agree on them.
    /// </summary>
    private static void CheckName(string name)
    {
        if (name.Length == 0 || name != name.Trim() || name.Any(c => c is < ' ' or > '~'))
            throw new Rejected($"use a plain ASCII name instead of '{name}'");
    }

    /// <summary>A masked or free-text value must not hide behind a name the server might match differently.</summary>
    private static void CheckMaskedNames(IEnumerable<Col> columns)
    {
        foreach (var column in columns)
            if (column is { CopyOnly: not null, Name: { } name }) CheckName(name);
    }

    private static IReadOnlyList<Col> Rename(IReadOnlyList<Col> columns, IList<Identifier> names)
    {
        if (names.Count == 0) return columns;
        if (names.Count != columns.Count) throw new Rejected("the column list does not match the query");
        return columns.Select((c, i) => c with { Name = Name(names[i]) }).ToList();
    }
}
