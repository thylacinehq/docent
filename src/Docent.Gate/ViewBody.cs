using System.Runtime.CompilerServices;
using Docent.Core;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace Docent.Gate;

/// <summary>What has been worked out about views during one check.</summary>
internal sealed class ViewTraces
{
    /// <summary>A UNION ALL with a protected column was read, in the query or in a view.</summary>
    public bool ProtectedUnion { get; set; }
    public Dictionary<TableName, IReadOnlyList<Col>> Done { get; } = [];
    public HashSet<TableName> Open { get; } = [];
    /// <summary>Columns produced by expanding * so far.</summary>
    public int Expanded { get; set; }
}

internal static class ViewBody
{
    private const int MaxLength = 200_000;

    private sealed record Parsed(SelectStatement? Body, IList<Identifier>? ColumnNames);

    /// <summary>
    /// The syntax tree depends only on the definition text, so it is kept for as long as the catalog
    /// object lives. What the policy makes of it is worked out again on every check.
    /// </summary>
    private static readonly ConditionalWeakTable<CatalogObject, Parsed> Cache = [];

    /// <summary>False unless the text is one view whose every construct the tracer knows.</summary>
    public static bool Read(CatalogObject view, out SelectStatement? body, out IList<Identifier>? columnNames)
    {
        var parsed = Cache.GetValue(view, Parse);
        body = parsed.Body;
        columnNames = parsed.ColumnNames;
        return body is not null;
    }

    private static Parsed Parse(CatalogObject view)
    {
        var refused = new Parsed(null, null);
        if (view.Definition is not { Length: <= MaxLength } text) return refused;

        var fragment = new TSql160Parser(initialQuotedIdentifiers: true).Parse(new StringReader(text), out var errors);
        if (errors.Count > 0
            || fragment is not TSqlScript { Batches: [{ Statements: [ViewStatementBody statement] }] })
            return refused;

        var check = new NodeCheck();
        statement.SelectStatement.Accept(check);
        if (check.Unsupported) return refused;

        return new Parsed(statement.SelectStatement, statement.Columns);
    }

    private sealed class NodeCheck : TSqlFragmentVisitor
    {
        public bool Unsupported { get; private set; }

        public override void Visit(TSqlFragment fragment)
        {
            var type = fragment.GetType();
            if (!Allowlists.Nodes.Contains(type) && type != typeof(MultiPartIdentifierCallTarget)) Unsupported = true;
        }
    }
}

/// <summary>Finds anything naming data that the binder did not visit.</summary>
internal sealed class Coverage(HashSet<TSqlFragment> seen) : TSqlFragmentVisitor
{
    public string? Missed { get; private set; }

    public override void Visit(TSqlFragment fragment)
    {
        if (fragment is ColumnReferenceExpression or NamedTableReference or QuerySpecification or FunctionCall
            && !seen.Contains(fragment))
            Missed ??= fragment.GetType().Name;
    }
}
