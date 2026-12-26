namespace Docent.MySql.Gate;

// Operator precedence is not kept. The rules depend only on which columns, functions and subqueries an
// expression reaches, and on whether a column is copied as it is.
internal abstract record Expr;

internal sealed record ColumnRef(IReadOnlyList<string> Parts) : Expr;

internal sealed record Literal(string? Integer = null, string? Text = null) : Expr;

/// <summary>Any operator, function or list: every child is a value that is used.</summary>
internal sealed record Node(IReadOnlyList<Expr> Children) : Expr;

/// <summary>Parentheses, or a unary + or -.</summary>
internal sealed record Wrapped(Expr Inner) : Expr;

/// <summary>column IS [NOT] NULL, standing alone as a condition.</summary>
internal sealed record NullTest(ColumnRef Column) : Expr;

internal sealed record Subquery(Query Query) : Expr;

internal sealed record Exists(Query Query) : Expr;

/// <summary>Star is set for * and name.*, with the names before the dot.</summary>
/// <param name="Written">The expression as typed, for telling which output an ORDER BY item means.</param>
internal sealed record Item(Expr? Expression, IReadOnlyList<string>? Star, string? Alias, string Written = "");

internal abstract record TableRef(string? Alias);

internal sealed record NamedTable(string? Schema, string Name, string? As) : TableRef(As);

internal sealed record DerivedTable(Query Query, string As, IReadOnlyList<string> Columns) : TableRef(As);

internal sealed record Join(TableRef Table, Expr? On);

/// <summary>One comma-separated entry of FROM: a first table and what is joined to it, left to right.</summary>
internal sealed record Chain(IReadOnlyList<Join> Joins);

internal abstract record Query
{
    public IReadOnlyList<Expr> OrderBy { get; init; } = [];
    public IReadOnlyList<string> OrderByWritten { get; init; } = [];
}

internal sealed record Select(
    bool Distinct,
    IReadOnlyList<Item> Items,
    IReadOnlyList<Chain> From,
    Expr? Where,
    IReadOnlyList<Expr> GroupBy,
    Expr? Having,
    bool Rollup) : Query;

internal sealed record SetOperation(bool UnionAll, Query Left, Query Right) : Query;

internal sealed record Parenthesised(Query Inner) : Query;

internal sealed record Cte(string Name, IReadOnlyList<string> Columns, Query Query);

internal sealed record Statement(IReadOnlyList<Cte> Ctes, Query Body);
