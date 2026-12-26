using Docent.Core;
using Google.Protobuf;
using PgSqlParser;

namespace Docent.Postgres.Gate;

/// <summary>A column of a FROM source or a query result, with the rule that follows its value.</summary>
internal sealed record Col(string? Name, ColumnName? Mask = null, ColumnName? Deny = null, ColumnName? Text = null)
{
    /// <summary>The column whose rule lets this value be copied as it is, but not used.</summary>
    public ColumnName? CopyOnly => Mask ?? Text;
}

/// <summary>One thing in a FROM clause. Table is set only for a named object used without an alias.</summary>
internal sealed record Source(string Exposed, TableName? Table, IReadOnlyList<Col> Columns);

internal sealed record Scope(Scope? Parent, IReadOnlyList<Source> Sources);

/// <summary>What has been worked out about views during one check.</summary>
internal sealed class ViewTraces
{
    public Dictionary<TableName, IReadOnlyList<Col>> Done { get; } = [];
    public HashSet<TableName> Open { get; } = [];
    /// <summary>Columns produced by expanding * so far.</summary>
    public int Expanded { get; set; }
    /// <summary>Queries bound so far. Nested recursive CTEs bind their anchors twice at every level.</summary>
    public int Queries { get; set; }
}

/// <summary>
/// Walks a SELECT the way PostgreSQL binds names, so that every column reference is tied to a known
/// column. A masked or free-text value may only be copied as it is; any other use of it is rejected,
/// except that a masked column may be tested with IS [NOT] NULL. Names are compared exactly, because
/// the parser has already folded unquoted ones as the server does.
///
/// With inView set it instead reads a view's body. The DBA wrote it, so using a protected column there
/// is not refused; it only records which output columns carry one. There Mask and Text mean a plain
/// copy of a masked or free-text column and Deny means a column the caller may not reference.
/// </summary>
internal sealed class Binder(Policy policy, ICatalog catalog, ViewTraces traces, bool inView = false)
{
    private const int MaxNameBytes = 63;
    private const int MaxColumns = 1664;       // PostgreSQL's own limit for one select list.
    private const int MaxExpanded = 100_000;
    private const int MaxQueries = 4_000;
    private const int MaxRepeat = 1000;

    private Dictionary<string, IReadOnlyList<Col>> _ctes = new(StringComparer.Ordinal);

    public HashSet<IMessage> Seen { get; } = new(ReferenceEqualityComparer.Instance);
    public HashSet<TableName> Tables { get; } = [];
    /// <summary>The queries that group on a masked column, so their rows come in the order of hidden values.</summary>
    public HashSet<SelectStmt> LabelGroups { get; } = new(ReferenceEqualityComparer.Instance);
    private bool _labelled;

    // ---- queries ----

    public IReadOnlyList<Col> Query(SelectStmt select, Scope? outer, bool exists = false)
    {
        Seen.Add(select);
        if (++traces.Queries > MaxQueries) throw new Rejected("the query has too many subqueries");

        // A WITH clause is visible to its own query and what is nested in it, and nowhere else.
        var saved = _ctes;
        if (select.WithClause is { } with)
        {
            _ctes = new(saved, StringComparer.Ordinal);
            foreach (var item in with.Ctes) Cte(item.CommonTableExpr, with.Recursive, outer);
        }

        var outputs = select.Op != SetOperation.SetopNone ? Combined(select, outer)
            : select.ValuesLists.Count > 0 ? Values(select, outer)
            : Specification(select, outer, exists);
        _ctes = saved;
        return outputs;
    }

    private void Cte(CommonTableExpr cte, bool recursive, Scope? outer)
    {
        var name = Name(cte.Ctename);
        if (_ctes.ContainsKey(name)) throw new Rejected($"'{name}' is defined twice");
        if (cte.Ctequery is not { NodeCase: Node.NodeOneofCase.SelectStmt })
            throw new Rejected($"only SELECT is allowed inside WITH; {PostgresQueryGate.Rewrite}");
        var query = cte.Ctequery.SelectStmt;
        var names = Strings(cte.Aliascolnames);

        var self = recursive && References(query, name);
        if (self)
        {
            if (query.Op != SetOperation.SetopUnion)
                throw new Rejected($"'{name}' refers to itself without a starting query");
            var start = Rename(Query(query.Larg, outer), names);
            Unrestricted(start);
            _ctes[name] = start;
        }

        var columns = Rename(Query(query, outer), names);
        if (self) Unrestricted(columns);
        _ctes[name] = columns;
    }

    private static bool References(IMessage message, string name)
    {
        if (message is RangeVar range) return range.Schemaname.Length == 0 && range.Relname == name;
        foreach (var child in Children(message))
            if (References(child, name)) return true;
        return false;
    }

    /// <summary>A recursive query can move values between columns, so it may carry none that are protected.</summary>
    private static void Unrestricted(IEnumerable<Col> columns)
    {
        if (columns.Any(c => c.CopyOnly is not null || c.Deny is not null))
            throw new Rejected("masked, free-text or restricted columns cannot be used in a recursive query");
    }

    private IReadOnlyList<Col> Combined(SelectStmt select, Scope? outer)
    {
        if (select.Larg is null || select.Rarg is null || select.TargetList.Count > 0 || select.FromClause.Count > 0)
            throw new Rejected("unsupported kind of query");
        var left = Query(select.Larg, outer);
        var right = Query(select.Rarg, outer);
        if (left.Count != right.Count) throw new Rejected("set operands have different column counts");
        if (!(select.Op == SetOperation.SetopUnion && select.All))
        {
            // These compare rows, which answers questions about the hidden value.
            NoMask(left, "UNION, EXCEPT or INTERSECT without ALL");
            NoMask(right, "UNION, EXCEPT or INTERSECT without ALL");
        }
        else if (!inView && policy.AllowGroupByMasked && left.Where((c, i) => c.Mask != right[i].Mask).Any())
        {
            // Equal values get equal labels, so a typed-in guess must not share a masked column.
            throw new Rejected("with allow_group_by_masked, UNION ALL cannot mix a masked column with other values");
        }

        var merged = left.Select((c, i) =>
            new Col(c.Name, c.Mask ?? right[i].Mask, c.Deny ?? right[i].Deny, c.Text ?? right[i].Text)).ToList();
        Tail(select, merged, outer, new Scope(outer, []));
        return merged;
    }

    private IReadOnlyList<Col> Values(SelectStmt select, Scope? outer)
    {
        var scope = new Scope(outer, []);
        ColumnName?[]? read = null;
        foreach (var row in select.ValuesLists)
        {
            var items = row.List.Items;
            read ??= new ColumnName?[items.Count];
            if (items.Count != read.Length) throw new Rejected("VALUES column count mismatch");
            for (var i = 0; i < read.Length; i++)
            {
                var found = Expression(items[i], scope);
                read[i] ??= found;
            }
        }

        var columns = read!.Select((deny, i) => new Col($"column{i + 1}", Deny: deny)).ToList();
        Tail(select, columns, outer, scope);
        return columns;
    }

    private IReadOnlyList<Col> Specification(SelectStmt select, Scope? outer, bool exists)
    {
        var sources = new List<Source>();
        foreach (var item in select.FromClause)
        {
            var added = From(item, outer, sources);
            var split = sources.Count;
            sources.AddRange(added);
            CheckDistinctNames(sources, split);
        }

        var scope = new Scope(outer, sources);
        Expression(select.WhereClause, scope);

        // EXISTS never reads its select list, unless the query compares or counts rows first.
        var unread = exists && select.GroupClause.Count == 0 && select.DistinctClause.Count == 0
                     && select.HavingClause is null;

        var outputs = new List<Col>();
        // The source columns the select list copies, for GROUP BY of a masked column.
        var copied = new List<(Source Source, Col Column)>();
        foreach (var item in select.TargetList)
        {
            var target = item.ResTarget;
            if (target.Val.NodeCase == Node.NodeOneofCase.ColumnRef)
            {
                var reference = target.Val.ColumnRef;
                if (reference.Fields[^1].NodeCase == Node.NodeOneofCase.AStar)
                {
                    Star(reference, sources, outputs, copied, unread);
                    continue;
                }

                var (source, column) = Resolve(reference, scope);
                copied.Add((source, column));
                outputs.Add(column with { Name = target.Name.Length > 0 ? Name(target.Name) : column.Name });
                continue;
            }

            var read = Expression(target.Val, scope);
            var name = target.Name.Length > 0 ? Name(target.Name) : FigureName(target.Val);
            outputs.Add(new Col(name, Deny: read));
        }

        _labelled = false;
        foreach (var item in select.GroupClause) Group(item, outputs, copied, scope, exists);
        if (_labelled) LabelGroups.Add(select);
        Expression(select.HavingClause, scope);
        foreach (var window in select.WindowClause) Expression(window, scope);

        if (select.DistinctClause.Any(d => d.NodeCase == Node.NodeOneofCase.None))
            NoMask(outputs, "SELECT DISTINCT");
        else
            foreach (var on in select.DistinctClause) SortTarget(on, outputs, scope);

        Tail(select, outputs, outer, scope);
        return outputs;
    }

    /// <summary>One GROUP BY item. A bare name means an input column first, then an output name.</summary>
    private void Group(Node item, List<Col> outputs, List<(Source Source, Col Column)> copied,
        Scope scope, bool exists)
    {
        var mayLabel = !inView && policy.AllowGroupByMasked && !exists;
        switch (item.NodeCase)
        {
            case Node.NodeOneofCase.GroupingSet:
                foreach (var inner in item.GroupingSet.Content) Group(inner, outputs, copied, scope, exists);
                return;

            case Node.NodeOneofCase.AConst when item.AConst.Ival is { } position:
                Grouped(outputs[Position(position.Ival, outputs.Count, "GROUP BY")], mayLabel);
                return;

            case Node.NodeOneofCase.ColumnRef when item.ColumnRef.Fields.All(f => f.NodeCase == Node.NodeOneofCase.String):
            {
                var fields = item.ColumnRef.Fields;
                if (fields.Count == 1
                    && !scope.Sources.Any(s => s.Columns.Any(c => c.Name == fields[0].String.Sval))
                    && outputs.Where(o => o.Name == fields[0].String.Sval).ToList() is { Count: > 0 } named)
                {
                    Seen.Add(item.ColumnRef);
                    foreach (var output in named) Grouped(output, mayLabel);
                    return;
                }

                var (source, column) = Resolve(item.ColumnRef, scope);
                var local = scope.Sources.Any(s => ReferenceEquals(s, source));
                Grouped(column, mayLabel && local);
                // The labels are only for values the caller sees.
                if (column.Mask is { } mask
                    && !copied.Any(c => ReferenceEquals(c.Source, source) && ReferenceEquals(c.Column, column)))
                    throw new Rejected($"masked column {mask.Table}.{mask.Column} can be in GROUP BY only if it is also selected");
                return;
            }

            default:
                Expression(item, scope);
                return;
        }
    }

    private void Grouped(Col column, bool mayLabel)
    {
        if (mayLabel && column is { Mask: not null, Text: null })
        {
            _labelled = true;
            return;
        }
        NoMask([column], "GROUP BY");
    }

    private void Tail(SelectStmt select, IReadOnlyList<Col> outputs, Scope? outer, Scope scope)
    {
        foreach (var item in select.SortClause) SortTarget(item.SortBy.Node, outputs, scope);
        Expression(select.LimitCount, scope);
        Expression(select.LimitOffset, scope);
    }

    /// <summary>ORDER BY and DISTINCT ON: a position or a bare output name means that output column.</summary>
    private void SortTarget(Node item, IReadOnlyList<Col> outputs, Scope scope)
    {
        if (item.NodeCase == Node.NodeOneofCase.AConst && item.AConst.Ival is { } position)
        {
            NoMask([outputs[Position(position.Ival, outputs.Count, "ORDER BY")]], "ORDER BY");
            return;
        }

        if (item.NodeCase == Node.NodeOneofCase.ColumnRef
            && item.ColumnRef.Fields is [{ NodeCase: Node.NodeOneofCase.String } only]
            && outputs.Where(o => o.Name == only.String.Sval).ToList() is { Count: > 0 } named)
        {
            NoMask(named, "ORDER BY");
            Seen.Add(item.ColumnRef);
            return;
        }

        Expression(item, scope);
    }

    private static int Position(int position, int count, string clause) =>
        position >= 1 && position <= count
            ? position - 1
            : throw new Rejected($"{clause} position is out of range");

    private void Star(ColumnRef reference, List<Source> sources, List<Col> outputs,
        List<(Source, Col)> copied, bool unread)
    {
        Seen.Add(reference);
        IReadOnlyList<Source> picked = sources;
        if (reference.Fields.Count > 1)
        {
            picked = Matching(sources, Strings(reference.Fields.Take(reference.Fields.Count - 1)));
            if (picked.Count != 1) throw new Rejected("the table before .* is unknown or ambiguous");
        }
        else if (sources.Count == 0)
        {
            throw new Rejected("SELECT * needs a FROM clause");
        }

        foreach (var source in picked)
        foreach (var column in source.Columns)
        {
            if (column.Deny is not null && !unread && !inView)
                throw new Rejected($"* includes the restricted column {column.Deny.Table}.{column.Deny.Column}; list the columns you need");
            if (outputs.Count >= MaxColumns || ++traces.Expanded > MaxExpanded)
                throw new Rejected("* expands to too many columns; list the columns you need");
            outputs.Add(column with { Deny = inView ? column.Deny : null });
            copied.Add((source, column));
        }
    }

    private void NoMask(IEnumerable<Col> columns, string where)
    {
        if (inView || columns.FirstOrDefault(c => c.CopyOnly is not null) is not { CopyOnly: { } rule } column) return;
        var kind = column.Mask is null ? "free-text" : "masked";
        throw new Rejected($"{kind} column {rule.Table}.{rule.Column} cannot be used in {where}");
    }

    // ---- expressions ----

    /// <summary>
    /// Every value reached from here is used, not just copied, so masked values are rejected. In a view,
    /// returns a protected column the value is computed from, if any.
    /// </summary>
    private ColumnName? Expression(IMessage? message, Scope scope)
    {
        switch (message)
        {
            case null:
                return null;
            case Node node:
                return node.NodeCase == Node.NodeOneofCase.None ? null : Expression(Children(node).Single(), scope);
            case ColumnRef reference:
            {
                var column = Resolve(reference, scope).Column;
                NoMask([column], "an expression, filter, join, grouping or sort");
                return Read(column);
            }
            // Whether a masked column is empty may be asked, but only of the column itself.
            case NullTest { Arg.NodeCase: Node.NodeOneofCase.ColumnRef } test:
            {
                var column = Resolve(test.Arg.ColumnRef, scope).Column;
                if (column.Text is not null) NoMask([column], "IS NULL");
                return Read(column);
            }
            case SubLink link:
                return Subquery(link, scope);
            case SelectStmt:
                throw new Rejected("unsupported kind of subquery");
            case FuncCall call:
                Function(call);
                break;
            case A_Expr expression:
                if (expression.Kind is not (A_Expr_Kind.AexprBetween or A_Expr_Kind.AexprNotBetween
                    or A_Expr_Kind.AexprBetweenSym or A_Expr_Kind.AexprNotBetweenSym))
                    Operator(expression.Name);
                break;
            case TypeCast cast:
                Type(cast.TypeName);
                break;
            case SQLValueFunction value:
                if (value.Op is < SQLValueFunctionOp.SvfopCurrentDate or > SQLValueFunctionOp.SvfopLocaltimestampN)
                    throw new Rejected("session and user values are not allowed");
                break;
        }

        ColumnName? found = null;
        foreach (var child in Children(message))
        {
            var read = Expression(child, scope);
            found ??= read;
        }

        return found;
    }

    private ColumnName? Read(Col column) => inView ? column.CopyOnly ?? column.Deny : null;

    private ColumnName? Subquery(SubLink link, Scope scope)
    {
        if (link.Subselect is not { NodeCase: Node.NodeOneofCase.SelectStmt })
            throw new Rejected("unsupported kind of subquery");
        if (link.OperName.Count > 0) Operator(link.OperName);

        switch (link.SubLinkType)
        {
            case SubLinkType.ExistsSublink:
                Query(link.Subselect.SelectStmt, scope, exists: true);
                return null;
            case SubLinkType.AnySublink or SubLinkType.AllSublink or SubLinkType.ExprSublink or SubLinkType.ArraySublink:
            {
                var tested = Expression(link.Testexpr, scope);
                var columns = Query(link.Subselect.SelectStmt, scope);
                NoMask(columns, "a subquery used as a value");
                return tested ?? columns.Select(Read).FirstOrDefault(c => c is not null);
            }
            default:
                throw new Rejected("unsupported kind of subquery");
        }
    }

    private static void Operator(IEnumerable<Node> name)
    {
        var parts = Strings(name);
        if (parts.Count == 2 && parts[0] == "pg_catalog") parts = [parts[1]];
        if (parts is not [var symbol] || !Allowlists.Operators.Contains(symbol))
            throw new Rejected($"operator '{string.Join('.', parts)}' is not allowed");
    }

    private static void Type(TypeName type)
    {
        var parts = Strings(type.Names);
        var written = string.Join('.', parts);
        if (parts.Count == 2 && parts[0] == "pg_catalog") parts = [parts[1]];
        if (parts is not [var name] || !Allowlists.Types.Contains(name))
            throw new Rejected($"type '{written}' is not allowed in a cast");
        // char(n) pads to n, so the number is bounded. An interval's is a set of field bits.
        var limit = name == "interval" ? short.MaxValue : MaxRepeat;
        foreach (var modifier in type.Typmods)
            if (modifier.NodeCase != Node.NodeOneofCase.AConst || modifier.AConst.Ival is not { } size || size.Ival > limit)
                throw new Rejected($"the size in a cast to {name} must be a number up to {limit}");
    }

    private void Function(FuncCall call)
    {
        var parts = Strings(call.Funcname);
        var written = string.Join('.', parts);
        if (parts.Count == 2 && parts[0] == "pg_catalog") parts = [parts[1]];
        if (parts is not [var name] || !Allowlists.Functions.Contains(name))
            throw new Rejected($"function '{written}' is not allowed");
        if (call.AggStar && name != "count") throw new Rejected($"{name}(*) is not allowed");
        if (name is "repeat" or "lpad" or "rpad") CheckSize(name, call);
        Seen.Add(call);
    }

    /// <summary>One call could otherwise build gigabytes on the server.</summary>
    private static void CheckSize(string name, FuncCall call)
    {
        var count = call.Args.Count >= 2 ? call.Args[1] : null;
        // The padding idiom repeat('0', 6 - length(x)) can be no longer than 6.
        if (name == "repeat" && count is { NodeCase: Node.NodeOneofCase.AExpr }
            && count.AExpr is { Lexpr: { } most, Rexpr.NodeCase: Node.NodeOneofCase.FuncCall } difference
            && Strings(difference.Name) is ["-"]
            && Strings(difference.Rexpr.FuncCall.Funcname) is ["length"])
            count = most;

        if (count is not { NodeCase: Node.NodeOneofCase.AConst } || count.AConst.Ival is not { } size
            || size.Ival > MaxRepeat
            || (name == "repeat" && call.Args[0] is not { NodeCase: Node.NodeOneofCase.AConst, AConst.Sval.Sval.Length: <= 100 }))
            throw new Rejected($"{name} needs a literal length up to {MaxRepeat}" + (name == "repeat" ? " and a short literal text" : ""));
    }

    // ---- column resolution ----

    private (Source Source, Col Column) Resolve(ColumnRef reference, Scope scope)
    {
        Seen.Add(reference);
        if (reference.Fields.Any(f => f.NodeCase != Node.NodeOneofCase.String))
            throw new Rejected("whole rows (table.*) are not allowed here");
        var parts = Strings(reference.Fields);
        if (parts.Count is < 1 or > 3) throw new Rejected("unsupported column reference");
        var name = parts[^1];
        var qualifier = parts.Take(parts.Count - 1).ToList();
        var written = string.Join('.', parts);
        if (Allowlists.SystemColumns.Contains(name) && !inView
            && !HasColumn(scope, name))
            throw new Rejected($"system column '{written}' is not allowed");

        for (var level = scope; level is not null; level = level.Parent)
        {
            var sources = qualifier.Count == 0 ? level.Sources : Matching(level.Sources, qualifier);
            if (sources.Count == 0) continue;
            if (qualifier.Count > 0 && sources.Count > 1) throw new Rejected($"'{written}' is ambiguous");

            var found = sources
                .SelectMany(s => s.Columns.Where(c => c.Name == name).Select(c => (Source: s, Column: c)))
                .ToList();
            if (found.Count > 1) throw new Rejected($"column '{written}' is ambiguous");
            if (found.Count == 1)
            {
                if (found[0].Column.Deny is { } deny && !inView)
                    throw new Rejected($"column '{written}' is restricted (it comes from {deny.Table}.{deny.Column})");
                return found[0];
            }

            // A qualified name that is not a column would be read as a function of the whole row.
            if (qualifier.Count > 0) break;
        }

        // An unknown bare name may be a table name, which PostgreSQL reads as the whole row.
        throw new Rejected($"unknown column '{written}'");
    }

    private static bool HasColumn(Scope? scope, string name)
    {
        for (var level = scope; level is not null; level = level.Parent)
            if (level.Sources.Any(s => s.Columns.Any(c => c.Name == name))) return true;
        return false;
    }

    private static IReadOnlyList<Source> Matching(IReadOnlyList<Source> sources, IReadOnlyList<string> qualifier) =>
        qualifier.Count switch
        {
            1 => sources.Where(s => s.Exposed == qualifier[0]).ToList(),
            2 => sources.Where(s => s.Table is { } t && Exactly(t, qualifier[0], qualifier[1])).ToList(),
            _ => throw new Rejected("database names are not allowed"),
        };

    private static bool Exactly(TableName table, string schema, string name) =>
        string.Equals(table.Schema, schema, StringComparison.Ordinal)
        && string.Equals(table.Name, name, StringComparison.Ordinal);

    /// <summary>Each side of a join has compared its own names, so only pairs across <paramref name="split"/> are left.</summary>
    private static void CheckDistinctNames(List<Source> sources, int split)
    {
        for (var i = 0; i < split; i++)
        for (var j = split; j < sources.Count; j++)
        {
            var (a, b) = (sources[i], sources[j]);
            if (a.Exposed == b.Exposed && (a.Table is null || b.Table is null || a.Table.Equals(b.Table)))
                throw new Rejected($"'{a.Exposed}' is used twice in one FROM clause");
        }
    }

    // ---- FROM ----

    /// <param name="left">What stands to the left in the same FROM clause, which LATERAL can see.</param>
    private List<Source> From(Node item, Scope? outer, IReadOnlyList<Source> left)
    {
        switch (item.NodeCase)
        {
            case Node.NodeOneofCase.RangeVar:
                return [Named(item.RangeVar)];

            case Node.NodeOneofCase.RangeSubselect:
            {
                var derived = item.RangeSubselect;
                if (derived.Subquery is not { NodeCase: Node.NodeOneofCase.SelectStmt })
                    throw new Rejected("unsupported kind of table source");
                var alias = Name(derived.Alias?.Aliasname);
                var seen = derived.Lateral ? new Scope(outer, left.ToList()) : outer;
                var columns = Rename(Query(derived.Subquery.SelectStmt, seen), Strings(derived.Alias!.Colnames));
                return [new Source(alias, null, columns)];
            }

            case Node.NodeOneofCase.JoinExpr:
            {
                var join = item.JoinExpr;
                var sources = From(join.Larg, outer, left);
                var split = sources.Count;
                sources.AddRange(From(join.Rarg, outer, left.Concat(sources).ToList()));
                CheckDistinctNames(sources, split);
                Expression(join.Quals, new Scope(outer, sources));
                return sources;
            }

            default:
                throw new Rejected("this table source is not allowed; functions in FROM are not supported");
        }
    }

    private Source Named(RangeVar range)
    {
        Seen.Add(range);
        if (range.Relpersistence != "p") throw new Rejected("unsupported kind of table source");
        var name = range.Relname;
        var schema = range.Schemaname;
        var alias = range.Alias is null ? null : Name(range.Alias.Aliasname);
        if (range.Alias is { Colnames.Count: > 0 })
            throw new Rejected("column names after a table alias are not supported; rename them in the select list");

        if (schema.Length == 0)
        {
            if (_ctes.TryGetValue(name, out var cte)) return new Source(alias ?? name, null, cte);
            throw new Rejected($"unknown table or view '{name}'; write the schema name before every table and view");
        }

        if (schema.StartsWith("pg_", StringComparison.OrdinalIgnoreCase)
            || schema.Equals("information_schema", StringComparison.OrdinalIgnoreCase))
            throw new Rejected("system schemas are not allowed");

        var found = catalog.All.Where(o => Exactly(o.Name, schema, name)).ToList();
        if (found is not [var only]) throw new Rejected($"unknown table or view '{schema}.{name}'");
        if (!inView && policy.OrderShowsProtected(only))
            throw new Rejected($"'{only.Name}' cannot be queried: it is stored or split in the order of a protected column, "
                + "so the order of rows would show its values. `docent check` tells the operator which");
        return new Source(alias ?? name, alias is null ? only.Name : null, Columns(only));
    }

    private IReadOnlyList<Col> Columns(CatalogObject found)
    {
        var bases = found.BaseTables;
        if (bases.Count == 0 || found.Columns.Count == 0 || found.Kind == ObjectKind.Synonym)
            throw new Rejected($"'{found.Name}' cannot be fully resolved");

        var all = bases.Append(found.Name).Distinct().ToList();
        foreach (var table in all)
        {
            if (table.Schema.StartsWith("pg_", StringComparison.OrdinalIgnoreCase)
                || table.Schema.Equals("information_schema", StringComparison.OrdinalIgnoreCase))
                throw new Rejected("system schemas are not allowed");
            if (policy.DenyTables.Contains(table)) throw new Rejected($"table '{table}' is restricted");
        }

        var isTable = found.Kind == ObjectKind.Table;
        if (isTable && (bases.Count != 1 || !bases[0].Equals(found.Name)))
            throw new Rejected($"'{found.Name}' cannot be fully resolved");

        // Exactly: a view may differ from a table it reads by nothing but case.
        bool Itself(TableName t) => Exactly(t, found.Name.Schema, found.Name.Name);

        IReadOnlyList<Col>? traced = null;
        if (!isTable)
        {
            // Does anything behind this view carry a column rule, or could it sit on a protected view?
            var ruled = policy.DenyColumns.Concat(policy.MaskColumns).Concat(policy.TextColumns).ToList();
            var readsRuled = ruled.Any(c => !Itself(c.Table) && bases.Contains(c.Table));
            var protectedNames = policy.DenyTables.Concat(ruled.Select(c => c.Table)).ToHashSet();
            var mayStack = catalog.All.Any(other => other.Kind != ObjectKind.Table && !Itself(other.Name)
                && protectedNames.Contains(other.Name)
                && other.BaseTables.Count > 0 && other.BaseTables.All(bases.Contains));
            if (readsRuled || mayStack) traced = Trace(found);
        }

        foreach (var table in all) Tables.Add(table);

        // Policy names ignore case, so these may catch a second object of the same spelling.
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
            return denied is null ? new Col(column, masked, Text: free) : new Col(column, Deny: denied);
        }).ToList();
    }

    /// <summary>Policy names ignore case, as in Docent.Core. That can only rule more columns, never fewer.</summary>
    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>Reads the view's body to find which of its columns carry protected values.</summary>
    private IReadOnlyList<Col> Trace(CatalogObject view)
    {
        var refused = $"'{view.Name}' reads a table with restricted or masked columns and its definition "
                      + "could not be checked; query the tables instead";
        if (view.Kind != ObjectKind.View || view.Definition is not { Length: <= 200_000 } definition)
            throw new Rejected(refused);
        if (traces.Done.TryGetValue(view.Name, out var done)) return done;
        if (!traces.Open.Add(view.Name) || traces.Open.Count > 16) throw new Rejected(refused);

        try
        {
            // pg_get_viewdef gives a bare SELECT; a CREATE VIEW statement is accepted too.
            if (Parser.Parse(definition) is not { Error: null, Value.Stmts: [var statement] }) throw new Rejected(refused);
            var (body, names) = statement.Stmt.NodeCase switch
            {
                Node.NodeOneofCase.SelectStmt => (statement.Stmt.SelectStmt, []),
                Node.NodeOneofCase.ViewStmt when statement.Stmt.ViewStmt.Query.NodeCase == Node.NodeOneofCase.SelectStmt =>
                    (statement.Stmt.ViewStmt.Query.SelectStmt, Strings(statement.Stmt.ViewStmt.Aliases)),
                _ => throw new Rejected(refused),
            };

            var shape = Shape.Check(body);
            var binder = new Binder(policy, catalog, traces, inView: true);
            var outputs = binder.Query(body, null).ToList();
            if (names.Count > outputs.Count) throw new Rejected(refused);
            for (var i = 0; i < names.Count; i++) outputs[i] = outputs[i] with { Name = names[i] };

            // What was read must be what the server says the view reads and returns.
            if (shape.Named.Any(n => !binder.Seen.Contains(n))
                || !binder.Tables.All(t => view.BaseTables.Contains(t)
                    || catalog.All.Any(o => o.Kind != ObjectKind.Table && o.Name.Equals(t)))
                || !outputs.Select(o => o.Name ?? "").SequenceEqual(view.Columns, StringComparer.Ordinal))
                throw new Rejected(refused);

            traces.Open.Remove(view.Name);
            return traces.Done[view.Name] = outputs;
        }
        catch (Rejected)
        {
            // The reason inside a view could quote its definition.
            throw new Rejected(refused);
        }
    }

    // ---- names and tree ----

    /// <summary>The server cuts longer names, so two different ones here could be the same one there.</summary>
    private static string Name(string? name)
    {
        if (string.IsNullOrEmpty(name)) throw new Rejected("a table alias is required");
        if (System.Text.Encoding.UTF8.GetByteCount(name) > MaxNameBytes) throw new Rejected("a name is too long");
        return name;
    }

    /// <summary>The name PostgreSQL gives an output column that has no alias; null for "?column?".</summary>
    private static string? FigureName(Node node) => Figure(node).Name;

    /// <summary>
    /// PostgreSQL's FigureColname. A cast keeps a strong name from its value and replaces a weak one
    /// with the type's, so the two kinds are told apart.
    /// </summary>
    private static (string? Name, bool Strong) Figure(Node node)
    {
        switch (node.NodeCase)
        {
            case Node.NodeOneofCase.ColumnRef:
                return Strings(node.ColumnRef.Fields.Where(f => f.NodeCase == Node.NodeOneofCase.String)) is [.., var last]
                    ? (last, true) : (null, false);
            case Node.NodeOneofCase.FuncCall:
                return (Strings(node.FuncCall.Funcname)[^1], true);
            case Node.NodeOneofCase.AExpr when node.AExpr.Kind == A_Expr_Kind.AexprNullif:
                return ("nullif", true);
            case Node.NodeOneofCase.TypeCast:
            {
                var inner = Figure(node.TypeCast.Arg);
                return inner.Strong ? inner : (Strings(node.TypeCast.TypeName.Names)[^1], false);
            }
            case Node.NodeOneofCase.CollateClause:
                return Figure(node.CollateClause.Arg);
            case Node.NodeOneofCase.CaseExpr:
            {
                var other = node.CaseExpr.Defresult is { } result ? Figure(result) : (null, false);
                return other.Strong ? other : ("case", false);
            }
            case Node.NodeOneofCase.CoalesceExpr:
                return ("coalesce", true);
            case Node.NodeOneofCase.MinMaxExpr:
                return (node.MinMaxExpr.Op == MinMaxOp.IsGreatest ? "greatest" : "least", true);
            case Node.NodeOneofCase.AArrayExpr:
                return ("array", true);
            case Node.NodeOneofCase.RowExpr:
                return ("row", true);
            case Node.NodeOneofCase.GroupingFunc:
                return ("grouping", true);
            case Node.NodeOneofCase.SqlvalueFunction:
            {
                var op = node.SqlvalueFunction.Op.ToString()["Svfop".Length..];
                if (op.EndsWith('N')) op = op[..^1];
                return (op switch
                {
                    "CurrentDate" => "current_date",
                    "CurrentTime" => "current_time",
                    "CurrentTimestamp" => "current_timestamp",
                    "Localtime" => "localtime",
                    "Localtimestamp" => "localtimestamp",
                    _ => null,
                }, true);
            }
            case Node.NodeOneofCase.SubLink:
                return node.SubLink.SubLinkType switch
                {
                    SubLinkType.ExistsSublink => ("exists", true),
                    SubLinkType.ArraySublink => ("array", true),
                    SubLinkType.ExprSublink => (FirstName(node.SubLink.Subselect.SelectStmt), true),
                    _ => (null, false),
                };
            default:
                return (null, false);
        }
    }

    private static string? FirstName(SelectStmt select)
    {
        while (select.Larg is not null) select = select.Larg;
        if (select.TargetList is not [var first, ..]) return null;
        return first.ResTarget.Name.Length > 0 ? first.ResTarget.Name : FigureName(first.ResTarget.Val);
    }

    private static List<string> Strings(IEnumerable<Node> nodes) => nodes.Select(n =>
        n.NodeCase == Node.NodeOneofCase.String ? n.String.Sval : throw new Rejected("unsupported name")).ToList();

    private static IReadOnlyList<Col> Rename(IReadOnlyList<Col> columns, IReadOnlyList<string> names)
    {
        // PostgreSQL lets the list be shorter; the rest keep their names.
        if (names.Count > columns.Count) throw new Rejected("the column list does not match the query");
        return columns.Select((c, i) => i < names.Count ? c with { Name = Name(names[i]) } : c).ToList();
    }

    private static IEnumerable<IMessage> Children(IMessage message)
    {
        foreach (var field in message.Descriptor.Fields.InDeclarationOrder())
        {
            var value = field.Accessor.GetValue(message);
            if (field.IsRepeated)
                foreach (var item in (System.Collections.IList)value) yield return (IMessage)item!;
            else if (value is IMessage child)
                yield return child;
        }
    }
}
