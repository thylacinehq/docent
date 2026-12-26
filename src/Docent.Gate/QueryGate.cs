using System.Globalization;
using Docent.Core;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace Docent.Gate;

/// <summary>Decides whether SQL may run. It reduces risk; it does not remove it.</summary>
public sealed class QueryGate : IQueryGate
{
    private const int MaxSqlLength = 50_000;
    private const int MaxTokens = 12_000;
    private const int MaxParenDepth = 40;
    /// <summary>Tables, views, CTE uses and subqueries in FROM clauses; binding cost grows with them.</summary>
    private const int MaxTableReferences = 256;
    private const string Rewrite =
        "write one SELECT statement, with values inline as constants instead of variables, "
        + "and a common table expression (WITH name AS (SELECT ...)) instead of a temp table";

    public GateDecision Check(string sql, Policy policy, ICatalog catalog)
    {
        // Parser and binder are recursive; a large stack plus the size limits keeps hostile input
        // from overflowing it, which would kill the process.
        GateDecision? decision = null;
        var thread = new Thread(() => decision = CheckSafely(sql, policy, catalog), 32 * 1024 * 1024);
        thread.Start();
        thread.Join();
        return decision ?? GateDecision.Reject("the query could not be checked");
    }

    private static GateDecision CheckSafely(string sql, Policy policy, ICatalog catalog)
    {
        try
        {
            var select = Parse(sql);
            var nodes = new NodeCheck();
            select.Accept(nodes);
            if (nodes.Unsupported is { } type)
            {
                throw new Rejected(type is nameof(VariableReference) or nameof(VariableTableReference)
                    ? $"variables are not allowed; {Rewrite}"
                    : $"unsupported SQL construct: {type}");
            }
            if (nodes.TableReferences > MaxTableReferences)
                throw new Rejected($"the query has more than {MaxTableReferences} table references; join fewer tables");

            var traces = new ViewTraces();
            var binder = new Binder(policy.CoveringComputed(catalog), catalog, traces);
            var outputs = binder.Statement(select);

            // Second net: nothing that names data may have been skipped by the binder.
            var coverage = new Coverage(binder.Seen);
            select.Accept(coverage);
            if (coverage.Missed is { } missed) throw new Rejected($"unsupported SQL construct: {missed}");

            var masked = outputs
                .Select((c, i) => c.Mask is null ? null : new MaskedOutput(i, c.Mask))
                .OfType<MaskedOutput>()
                .ToList();
            var freeText = outputs
                .Select((c, i) => c.Mask is null && c.Text is not null ? new MaskedOutput(i, c.Text, FreeText: true) : null)
                .OfType<MaskedOutput>()
                .ToList();
            return new GateDecision(true, null, binder.Tables.ToList(), masked)
            {
                FreeText = freeText,
                SortTies = binder.LabelGroups.Count == 0 && !traces.ProtectedUnion
                    ? null : HiddenOrder(select, binder.LabelGroups, traces.ProtectedUnion, outputs),
            };
        }
        catch (Rejected r)
        {
            return GateDecision.Reject(r.Message);
        }
        catch (Exception)
        {
            return GateDecision.Reject("the query could not be checked");
        }
    }

    /// <summary>
    /// Groups of a masked column, and ties in a union with one, come in an order that follows hidden values. The
    /// server can undo that for the rows it returns, only where nothing has yet turned the order into a value or
    /// a choice of rows. Groups must also be those of the outermost query.
    /// </summary>
    private static List<int> HiddenOrder(
        SelectStatement select, HashSet<QuerySpecification> grouped, bool union, IReadOnlyList<Col> outputs)
    {
        var uses = new OrderUses();
        select.Accept(uses);
        var spec = select.QueryExpression as QuerySpecification;
        if (uses.Choosing || (union && uses.Joining) || (grouped.Count > 0 && JoinsGroups(spec)) || grouped.Any(g => !ReferenceEquals(g, spec)))
            throw new Rejected("grouping on a masked column (only in the outermost SELECT) and UNION ALL over a "
                + "protected column cannot be used with TOP, OFFSET, OVER, STRING_AGG or FOR XML");

        var elements = spec?.SelectElements.OfType<SelectScalarExpression>().ToList() ?? [];
        // With * the positions of the outputs do not follow the select list.
        var listed = spec is not null && elements.Count == spec.SelectElements.Count;

        // The same expression gives the same text; only quoted text depends on case.
        static string Written(TSqlFragment e) => string.Join(' ', e.ScriptTokenStream
            .Skip(e.FirstTokenIndex).Take(e.LastTokenIndex - e.FirstTokenIndex + 1)
            .Where(t => t.TokenType is not (TSqlTokenType.WhiteSpace or TSqlTokenType.SingleLineComment
                or TSqlTokenType.MultilineComment))
            .Select(t => t.TokenType is TSqlTokenType.AsciiStringLiteral or TSqlTokenType.UnicodeStringLiteral
                ? t.Text : t.Text.ToUpperInvariant()));

        int? Position(ScalarExpression expression)
        {
            if (expression is IntegerLiteral literal)
                return int.TryParse(literal.Value, out var at) && at >= 1 && at <= outputs.Count ? at - 1 : null;
            if (expression is ColumnReferenceExpression { MultiPartIdentifier.Identifiers: [var only] })
                for (var i = 0; i < outputs.Count; i++)
                    if (string.Equals(outputs[i].Name, only.Value, StringComparison.OrdinalIgnoreCase)) return i;
            for (var i = 0; listed && i < elements.Count; i++)
                if (Written(elements[i].Expression) == Written(expression)) return i;
            return null;
        }

        return Leading((select.QueryExpression.OrderByClause?.OrderByElements ?? []).Select(e => Position(e.Expression)));
    }

    /// <summary>
    /// The sort positions up to the first item that is not selected. Fewer positions only put more rows in the
    /// order of what they show, so this is safe; with none at all the order asked for would be lost.
    /// </summary>
    private static List<int> Leading(IEnumerable<int?> positions)
    {
        var all = positions.ToList();
        var known = all.TakeWhile(p => p is not null).Select(p => p!.Value).ToList();
        return all.Count > 0 && known.Count == 0
            ? throw new Rejected("when grouping on a masked column, or using UNION ALL over a protected one, the first "
                + "ORDER BY item must be a selected column or expression")
            : known;
    }

    /// <summary>
    /// STRING_AGG and FOR XML over the grouped rows keep whatever order the sort behind the grouping left, which
    /// follows hidden values. A subquery sorts its own rows.
    /// </summary>
    private static bool JoinsGroups(QuerySpecification? spec)
    {
        var uses = new OrderUses { OwnLevelOnly = true };
        foreach (var element in spec?.SelectElements ?? []) element.Accept(uses);
        spec?.HavingClause?.Accept(uses);
        return uses.Joining || spec?.ForClause is not null;
    }

    /// <summary>What turns the order of rows into a value, or into which rows are kept.</summary>
    private sealed class OrderUses : TSqlFragmentVisitor
    {
        /// <summary>Rows are picked or numbered by their order.</summary>
        public bool Choosing { get; private set; }
        /// <summary>Rows are joined into one value in their order.</summary>
        public bool Joining { get; private set; }
        public bool OwnLevelOnly { get; init; }
        public override void ExplicitVisit(ScalarSubquery node)
        {
            if (!OwnLevelOnly) base.ExplicitVisit(node);
        }
        public override void Visit(OverClause node) => Choosing = true;
        public override void Visit(TopRowFilter node) => Choosing = true;
        public override void Visit(OffsetClause node) => Choosing = true;
        public override void Visit(XmlForClause node) => Joining = true;
        public override void Visit(FunctionCall node) =>
            Joining |= string.Equals(node.FunctionName.Value, "STRING_AGG", StringComparison.OrdinalIgnoreCase);
    }

    private static SelectStatement Parse(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql)) throw new Rejected("empty query");
        if (sql.Length > MaxSqlLength) throw new Rejected("query is too long");

        var parser = new TSql160Parser(initialQuotedIdentifiers: true);
        var tokens = parser.GetTokenStream(new StringReader(sql), out var lexErrors);
        if (lexErrors.Count > 0) throw new Rejected("could not parse: " + lexErrors[0].Message);
        CheckTokens(sql, tokens);

        var fragment = parser.Parse(tokens, out var errors);
        if (errors.Count > 0) throw new Rejected("could not parse: " + errors[0].Message);
        if (fragment is not TSqlScript { Batches: [{ Statements: [var statement] }] })
            throw new Rejected($"exactly one statement is allowed; {Rewrite}");
        if (statement is not SelectStatement select) throw new Rejected($"only SELECT is allowed; {Rewrite}");
        if (select.Into is not null || select.On is not null) throw new Rejected($"SELECT INTO is not allowed; {Rewrite}");
        if (select.ComputeClauses.Count > 0) throw new Rejected("COMPUTE is not allowed");
        return select;
    }

    /// <summary>Refuses characters that SQL Server and the parser might read differently.</summary>
    private static void CheckTokens(string sql, IList<TSqlParserToken> tokens)
    {
        if (tokens.Count > MaxTokens) throw new Rejected("query is too long");
        var depth = 0;
        foreach (var token in tokens)
        {
            if (token.TokenType == TSqlTokenType.LeftParenthesis && ++depth > MaxParenDepth)
                throw new Rejected("query is nested too deeply");
            if (token.TokenType == TSqlTokenType.RightParenthesis) depth--;

            if (token.Text is not { } text
                || token.TokenType is TSqlTokenType.AsciiStringLiteral or TSqlTokenType.UnicodeStringLiteral)
                continue;
            // The parser treats GO as a batch separator; the server would run it as a procedure call.
            if (text.Equals("GO", StringComparison.OrdinalIgnoreCase))
                throw new Rejected("GO is not allowed");
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                if (c is ' ' or '\t' or '\n') continue;
                if (c == '\r')
                {
                    // A lone carriage return may or may not end a line comment.
                    var next = token.Offset + i + 1;
                    if (next < sql.Length && sql[next] == '\n') continue;
                    throw new Rejected("query contains a carriage return without a line feed");
                }
                if (char.IsControl(c) || char.GetUnicodeCategory(c) is UnicodeCategory.Format
                        or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
                        or UnicodeCategory.SpaceSeparator)
                    throw new Rejected("query contains a control or unusual space character");
            }
        }
    }

    private sealed class NodeCheck : TSqlFragmentVisitor
    {
        public string? Unsupported { get; private set; }
        public int TableReferences { get; private set; }

        public override void Visit(TSqlFragment fragment)
        {
            if (fragment is TableReference and not (QualifiedJoin or UnqualifiedJoin or JoinParenthesisTableReference))
                TableReferences++;
            if (!Allowlists.Nodes.Contains(fragment.GetType())) Unsupported ??= fragment.GetType().Name;
        }
    }
}

internal sealed class Rejected(string message) : Exception(message);
