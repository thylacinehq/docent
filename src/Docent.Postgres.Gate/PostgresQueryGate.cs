using Docent.Core;
using Google.Protobuf;
using PgSqlParser;

namespace Docent.Postgres.Gate;

/// <summary>
/// Decides whether PostgreSQL text may run. It reduces risk; it does not remove it.
///
/// The decision holds only if the runner sends the text to PostgreSQL unchanged, with an empty
/// search_path and standard_conforming_strings on. Every table must be written with its schema, so that
/// an empty search_path leaves functions, operators and types to be found in pg_catalog alone.
/// </summary>
public sealed partial class PostgresQueryGate : IQueryGate
{
    private const int MaxSqlLength = 50_000;
    private const int MaxTokens = 12_000;
    private const int MaxParenDepth = 40;
    private const int MaxTableReferences = 256;

    internal const string Rewrite =
        "write one SELECT statement, with values inline as constants instead of parameters, "
        + "and a common table expression (WITH name AS (SELECT ...)) instead of a temporary table";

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
            var shape = Shape.Check(select);
            if (shape.TableReferences > MaxTableReferences)
                throw new Rejected($"the query has more than {MaxTableReferences} table references; join fewer tables");

            var binder = new Binder(policy.CoveringComputed(catalog), catalog, new ViewTraces());
            var outputs = binder.Query(select, null);

            // Second net: nothing that names data may have been skipped by the binder.
            if (shape.Named.FirstOrDefault(n => !binder.Seen.Contains(n)) is { } missed)
                throw new Rejected($"unsupported SQL construct: {missed.Descriptor.Name}");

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
                SortTies = binder.LabelGroups.Count == 0 ? null : LabelOrder(select, shape, binder.LabelGroups, outputs),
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
    /// Groups of a masked column come in the order of the hidden values. The server can undo that only for the
    /// outermost query, and only where nothing has yet turned the order into a value or a choice of rows.
    /// </summary>
    private static List<int> LabelOrder(SelectStmt select, Shape shape, HashSet<SelectStmt> grouped, IReadOnlyList<Col> outputs)
    {
        if (grouped.Any(g => !ReferenceEquals(g, select)) || select.LimitCount is not null || select.LimitOffset is not null
            || select.WindowClause.Count > 0 || select.DistinctClause.Count > 0
            || shape.Named.OfType<FuncCall>().Any(f => f.Over is not null || JoinsInOrder(f)))
            throw new Rejected("grouping on a masked column is allowed only in the outermost SELECT, without DISTINCT, "
                + "LIMIT, OFFSET, OVER, string_agg, array_agg or json_agg");

        var targets = select.TargetList.Select(t => t.ResTarget).ToList();
        // With * the positions of the outputs do not follow the select list.
        var listed = targets.Count == outputs.Count;

        // Where in the text a node stands is not part of what it says.
        static string Written(Node node) => Location().Replace(node.ToString(), "");

        int? Position(Node node)
        {
            if (node.NodeCase == Node.NodeOneofCase.AConst && node.AConst.Ival is { } position)
                return position.Ival >= 1 && position.Ival <= outputs.Count ? position.Ival - 1 : null;
            if (node.NodeCase == Node.NodeOneofCase.ColumnRef
                && node.ColumnRef.Fields is [{ NodeCase: Node.NodeOneofCase.String } only])
                for (var i = 0; i < outputs.Count; i++)
                    if (outputs[i].Name == only.String.Sval) return i;
            for (var i = 0; listed && i < targets.Count; i++)
                if (Written(targets[i].Val) == Written(node)) return i;
            return null;
        }

        // Stopping at the first item that is not selected is safe: it only puts more rows in the order of what
        // they show. With none at all the order asked for would be lost.
        var all = select.SortClause.Select(item => Position(item.SortBy.Node)).ToList();
        var known = all.TakeWhile(p => p is not null).Select(p => p!.Value).ToList();
        return all.Count > 0 && known.Count == 0
            ? throw new Rejected("when grouping on a masked column, the first ORDER BY item must be a selected column "
                + "or expression")
            : known;
    }

    // Within a group these keep whatever order the sort behind the grouping left, which follows hidden values.
    private static bool JoinsInOrder(FuncCall call) =>
        call.Funcname[^1].String.Sval is "string_agg" or "array_agg" or "json_agg" or "jsonb_agg";

    [System.Text.RegularExpressions.GeneratedRegex("\"location\": -?[0-9]+,?")]
    private static partial System.Text.RegularExpressions.Regex Location();

    private static SelectStmt Parse(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql)) throw new Rejected("empty query");
        if (sql.Length > MaxSqlLength) throw new Rejected("query is too long");
        CheckCharacters(sql);
        CheckTokens(sql);

        var parsed = Parser.Parse(sql);
        if (parsed.Error is { } error) throw new Rejected("could not parse: " + error.Message);
        if (parsed.Value is not { Stmts: [var only] })
            throw new Rejected($"exactly one statement is allowed; {Rewrite}");
        if (only.Stmt is not { NodeCase: Node.NodeOneofCase.SelectStmt })
            throw new Rejected($"only SELECT is allowed; {Rewrite}");
        return only.Stmt.SelectStmt;
    }

    /// <summary>A NUL would cut the text short in C code; a lone surrogate has no UTF-8 form.</summary>
    private static void CheckCharacters(string sql)
    {
        for (var i = 0; i < sql.Length; i++)
        {
            var c = sql[i];
            if (char.IsControl(c) && c is not ('\t' or '\n' or '\r'))
                throw new Rejected("query contains a control character");
            if (char.IsHighSurrogate(c) && i + 1 < sql.Length && char.IsLowSurrogate(sql[i + 1])) i++;
            else if (char.IsSurrogate(c)) throw new Rejected("query contains a broken character");
        }
    }

    /// <summary>Refuses text that the server might read differently from the parser here.</summary>
    private static void CheckTokens(string sql)
    {
        var scanned = Parser.Scan(sql);
        if (scanned.Error is { } error) throw new Rejected("could not parse: " + error.Message);
        var tokens = scanned.Value!.Tokens;
        if (tokens.Count > MaxTokens) throw new Rejected("query is too long");

        var depth = 0;
        foreach (var token in tokens)
        {
            if (token.Token is Token.SqlComment or Token.CComment) continue;
            var text = sql.AsSpan(token.Start, token.End - token.Start);
            if (text is "(" && ++depth > MaxParenDepth) throw new Rejected("query is nested too deeply");
            if (text is ")") depth--;

            switch (token.Token)
            {
                case Token.Usconst or Token.Uident:
                    throw new Rejected("U& literals and names are not allowed; write the characters themselves");
                case Token.Sconst:
                    // With standard_conforming_strings off, a backslash would move the end of the literal.
                    if (text is ['\'', ..] && text.Contains('\\'))
                        throw new Rejected("write a text constant that has a backslash as E'...'");
                    break;
                case Token.Iconst or Token.Fconst:
                    // Newer servers read 0x1F and 1_000 as numbers; older ones split them in two.
                    foreach (var c in text)
                        if (!(char.IsAsciiDigit(c) || c is '.' or 'e' or 'E' or '+' or '-'))
                            throw new Rejected("write numbers in plain decimal form");
                    break;
                default:
                    // How an unquoted non-ASCII name is case-folded depends on the server's encoding.
                    if (text is not ['"', ..] && !System.Text.Ascii.IsValid(text))
                        throw new Rejected("put names with non-ASCII characters in double quotes");
                    break;
            }
        }
    }
}

internal sealed class Rejected(string message) : Exception(message);

/// <summary>
/// Walks every message of the parse tree. A node type that is not listed, or a field of a listed node
/// that is set and not listed, is rejected. This is what makes the gate fail closed.
/// </summary>
internal sealed class Shape
{
    private const int MaxDepth = 600;

    /// <summary>Every node that names data, for the check that the binder visited it.</summary>
    public List<IMessage> Named { get; } = [];
    public int TableReferences { get; private set; }

    public static Shape Check(IMessage root)
    {
        var shape = new Shape();
        shape.Visit(root, 0);
        return shape;
    }

    private void Visit(IMessage message, int depth)
    {
        if (depth > MaxDepth) throw new Rejected("query is nested too deeply");

        if (message is Node node)
        {
            // An empty node is how plain DISTINCT is written.
            if (node.NodeCase != Node.NodeOneofCase.None)
                Visit((IMessage)Node.Descriptor.FindFieldByNumber((int)node.NodeCase).Accessor.GetValue(node), depth + 1);
            return;
        }

        var type = message.Descriptor.Name;
        if (!Allowlists.Nodes.TryGetValue(type, out var allowed))
            throw new Rejected($"unsupported SQL construct: {type}");
        if (message is ColumnRef or RangeVar or SelectStmt or FuncCall) Named.Add(message);
        if (message is RangeVar or RangeSubselect) TableReferences++;

        foreach (var field in message.Descriptor.Fields.InDeclarationOrder())
        {
            var value = field.Accessor.GetValue(message);
            if (value is null) continue;
            if (field.IsRepeated)
            {
                var list = (System.Collections.IList)value;
                if (list.Count == 0) continue;
                Allow(type, field.PropertyName, allowed);
                foreach (var item in list) Visit((IMessage)item!, depth + 1);
            }
            else if (value is IMessage child)
            {
                Allow(type, field.PropertyName, allowed);
                Visit(child, depth + 1);
            }
            else if (!IsDefault(value))
            {
                Allow(type, field.PropertyName, allowed);
            }
        }
    }

    private static bool IsDefault(object value) => value switch
    {
        string s => s.Length == 0,
        bool b => !b,
        ByteString bytes => bytes.IsEmpty,
        _ => Convert.ToInt64(value) == 0,
    };

    private static void Allow(string type, string field, HashSet<string> allowed)
    {
        if (field == "Location" || allowed.Contains(field)) return;
        throw new Rejected(field switch
        {
            "IntoClause" => $"SELECT INTO is not allowed; {PostgresQueryGate.Rewrite}",
            "LockingClause" => "FOR UPDATE and FOR SHARE are not allowed",
            "IsNatural" or "UsingClause" => "NATURAL and USING joins are not supported; write the condition with ON",
            "Indirection" => "field selection and subscripts after a value are not supported",
            "Catalogname" => "database names are not allowed",
            _ => $"unsupported SQL construct: {type}.{field}",
        });
    }
}
