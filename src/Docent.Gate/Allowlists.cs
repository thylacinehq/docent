using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace Docent.Gate;

/// <summary>Everything the gate accepts is listed here. Anything missing is rejected.</summary>
internal static class Allowlists
{
    private static HashSet<string> Words(string words) =>
        new(words.Split((char[])[' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);

    /// <summary>Built-ins that only compute over their arguments. None reads server, login or catalog state.</summary>
    public static readonly HashSet<string> Functions = Words("""
        COUNT COUNT_BIG SUM AVG MIN MAX STDEV STDEVP VAR VARP STRING_AGG CHECKSUM_AGG GROUPING GROUPING_ID
        APPROX_COUNT_DISTINCT PERCENTILE_CONT PERCENTILE_DISC
        ROW_NUMBER RANK DENSE_RANK NTILE LAG LEAD FIRST_VALUE LAST_VALUE PERCENT_RANK CUME_DIST
        LEN DATALENGTH SUBSTRING LEFT RIGHT LTRIM RTRIM TRIM UPPER LOWER REPLACE STUFF CHARINDEX PATINDEX
        CONCAT CONCAT_WS FORMAT REPLICATE SPACE REVERSE STR CHAR NCHAR ASCII UNICODE QUOTENAME TRANSLATE
        SOUNDEX DIFFERENCE
        GETDATE GETUTCDATE SYSDATETIME SYSUTCDATETIME SYSDATETIMEOFFSET DATEADD DATEDIFF DATEDIFF_BIG
        DATEPART DATENAME DATETRUNC DATE_BUCKET YEAR MONTH DAY EOMONTH DATEFROMPARTS DATETIMEFROMPARTS
        DATETIME2FROMPARTS SMALLDATETIMEFROMPARTS TIMEFROMPARTS DATETIMEOFFSETFROMPARTS ISDATE SWITCHOFFSET
        TODATETIMEOFFSET
        ABS CEILING FLOOR ROUND SIGN POWER SQRT SQUARE EXP LOG LOG10 PI RAND SIN COS TAN ASIN ACOS ATAN
        ATN2 COT DEGREES RADIANS GREATEST LEAST
        ISNULL ISNUMERIC CHOOSE JSON_VALUE JSON_QUERY ISJSON NEWID CHECKSUM BINARY_CHECKSUM HASHBYTES
        """);

    public static readonly HashSet<string> Aggregates =
        Words("COUNT COUNT_BIG SUM AVG MIN MAX STDEV STDEVP VAR VARP");

    /// <summary>Functions whose first argument is a date part keyword, which parses like a column.</summary>
    public static readonly HashSet<string> DatePartFunctions =
        Words("DATEADD DATEDIFF DATEDIFF_BIG DATEPART DATENAME DATETRUNC DATE_BUCKET");

    public static readonly HashSet<string> DateParts = Words("""
        year yy yyyy quarter qq q month mm m dayofyear dy y day dd d week wk ww weekday dw w hour hh
        minute mi n second ss s millisecond ms microsecond mcs nanosecond ns tzoffset tz iso_week isowk isoww
        """);

    /// <summary>Exact syntax tree node types. A construct that produces any other node is rejected.</summary>
    public static readonly HashSet<Type> Nodes =
    [
        typeof(TSqlScript), typeof(TSqlBatch), typeof(SelectStatement), typeof(WithCtesAndXmlNamespaces),
        typeof(CommonTableExpression), typeof(QuerySpecification), typeof(BinaryQueryExpression),
        typeof(QueryParenthesisExpression), typeof(SelectScalarExpression), typeof(SelectStarExpression),
        typeof(IdentifierOrValueExpression), typeof(Identifier), typeof(MultiPartIdentifier),
        typeof(SchemaObjectName), typeof(FromClause), typeof(WhereClause), typeof(HavingClause),
        typeof(GroupByClause), typeof(ExpressionGroupingSpecification), typeof(RollupGroupingSpecification),
        typeof(CubeGroupingSpecification), typeof(GroupingSetsGroupingSpecification),
        typeof(CompositeGroupingSpecification), typeof(GrandTotalGroupingSpecification),
        typeof(OrderByClause), typeof(ExpressionWithSortOrder), typeof(OffsetClause), typeof(TopRowFilter),
        typeof(XmlForClause), typeof(XmlForClauseOption),
        typeof(MaxLiteral), typeof(LiteralOptimizerHint), typeof(OptimizerHint),

        typeof(NamedTableReference), typeof(TableHint), typeof(QueryDerivedTable), typeof(InlineDerivedTable),
        typeof(RowValue), typeof(QualifiedJoin), typeof(UnqualifiedJoin), typeof(JoinParenthesisTableReference),
        typeof(PivotedTableReference), typeof(UnpivotedTableReference), typeof(GlobalFunctionTableReference),
        typeof(SchemaObjectFunctionTableReference),

        typeof(ColumnReferenceExpression), typeof(FunctionCall), typeof(OverClause), typeof(WithinGroupClause),
        typeof(WindowFrameClause), typeof(WindowDelimiter), typeof(ScalarSubquery),
        typeof(ParenthesisExpression), typeof(BinaryExpression), typeof(UnaryExpression),
        typeof(SearchedCaseExpression), typeof(SimpleCaseExpression), typeof(SearchedWhenClause),
        typeof(SimpleWhenClause), typeof(CoalesceExpression), typeof(NullIfExpression), typeof(IIfCall),
        typeof(CastCall), typeof(ConvertCall), typeof(TryCastCall), typeof(TryConvertCall), typeof(ParseCall),
        typeof(TryParseCall), typeof(LeftFunctionCall), typeof(RightFunctionCall), typeof(ParameterlessCall),
        typeof(AtTimeZoneCall), typeof(SqlDataTypeReference), typeof(XmlDataTypeReference),

        typeof(IntegerLiteral), typeof(NumericLiteral), typeof(RealLiteral), typeof(MoneyLiteral),
        typeof(StringLiteral), typeof(NullLiteral), typeof(BinaryLiteral), typeof(IdentifierLiteral),
        typeof(ExpressionCallTarget),

        typeof(BooleanComparisonExpression), typeof(BooleanBinaryExpression), typeof(BooleanNotExpression),
        typeof(BooleanParenthesisExpression), typeof(BooleanIsNullExpression), typeof(BooleanTernaryExpression),
        typeof(InPredicate), typeof(LikePredicate), typeof(ExistsPredicate), typeof(SubqueryComparisonPredicate),
        typeof(DistinctPredicate),
    ];
}
