namespace Docent.Postgres.Gate;

/// <summary>Everything the gate accepts is listed here. Anything missing is rejected.</summary>
internal static class Allowlists
{
    private static HashSet<string> Words(string words) =>
        new(words.Split((char[])[' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);

    /// <summary>
    /// Built-ins that only compute over their arguments. None reads files, settings, the session or the
    /// catalog, changes anything, sleeps, takes a lock, or runs text as SQL.
    /// </summary>
    public static readonly HashSet<string> Functions = Words("""
        count sum avg min max stddev stddev_pop stddev_samp variance var_pop var_samp corr string_agg array_agg
        json_agg jsonb_agg bool_and bool_or every percentile_cont percentile_disc mode
        row_number rank dense_rank ntile lag lead first_value last_value nth_value percent_rank cume_dist
        length char_length character_length octet_length substring substr left right ltrim rtrim btrim upper lower
        initcap replace translate reverse strpos position overlay split_part concat concat_ws starts_with ascii chr
        md5 lpad rpad repeat regexp_replace regexp_match like_escape similar_to_escape overlaps
        now clock_timestamp statement_timestamp transaction_timestamp date_trunc date_part extract date_bin age
        make_date make_time make_timestamp make_timestamptz make_interval to_char to_date to_timestamp to_number
        timezone
        abs ceil ceiling floor round trunc sign power sqrt cbrt exp ln log log10 mod div gcd lcm pi random sin cos
        tan asin acos atan atan2 cot degrees radians width_bucket
        json_extract_path_text jsonb_extract_path_text json_array_length jsonb_array_length array_length
        cardinality array_to_string string_to_array
        """);

    public static readonly HashSet<string> Operators = Words("""
        = <> < > <= >= + - * / % ^ || ~~ !~~ ~~* !~~* ~ !~ ~* !~* -> ->> #> #>> @> <@ ? ?| ?& && & | # << >> @ |/ ||/
        """);

    /// <summary>No reg* types or oid: casting text to those looks names up in the catalog.</summary>
    public static readonly HashSet<string> Types = Words("""
        int2 int4 int8 numeric float4 float8 text varchar bpchar bool date time timetz timestamp timestamptz
        interval uuid bytea json jsonb
        """);

    /// <summary>Columns every table has without listing them.</summary>
    public static readonly HashSet<string> SystemColumns = Words("ctid xmin xmax cmin cmax tableoid oid");

    /// <summary>Node type to the fields of it that may be set. Location is always allowed.</summary>
    public static readonly IReadOnlyDictionary<string, HashSet<string>> Nodes =
        new Dictionary<string, string>
        {
            ["SelectStmt"] = "DistinctClause TargetList FromClause WhereClause GroupClause GroupDistinct HavingClause "
                             + "WindowClause ValuesLists SortClause LimitOffset LimitCount LimitOption WithClause Op All "
                             + "Larg Rarg",
            ["WithClause"] = "Ctes Recursive",
            ["CommonTableExpr"] = "Ctename Aliascolnames Ctematerialized Ctequery",
            ["ResTarget"] = "Name Val",
            ["ColumnRef"] = "Fields",
            ["A_Star"] = "",
            ["String"] = "Sval",
            ["Integer"] = "Ival",
            ["Float"] = "Fval",
            ["Boolean"] = "Boolval",
            ["BitString"] = "Bsval",
            ["A_Const"] = "Ival Fval Boolval Sval Bsval Isnull",
            ["List"] = "Items",
            ["RangeVar"] = "Schemaname Relname Inh Relpersistence Alias",
            ["Alias"] = "Aliasname Colnames",
            ["JoinExpr"] = "Jointype Larg Rarg Quals",
            ["RangeSubselect"] = "Lateral Subquery Alias",
            ["FuncCall"] = "Funcname Args AggOrder AggFilter Over AggWithinGroup AggStar AggDistinct Funcformat",
            ["WindowDef"] = "Name Refname PartitionClause OrderClause FrameOptions StartOffset EndOffset",
            ["SortBy"] = "Node SortbyDir SortbyNulls",
            ["A_Expr"] = "Kind Name Lexpr Rexpr RexprListStart RexprListEnd",
            ["BoolExpr"] = "Boolop Args",
            ["NullTest"] = "Arg Nulltesttype Argisrow",
            ["BooleanTest"] = "Arg Booltesttype",
            ["CaseExpr"] = "Arg Args Defresult",
            ["CaseWhen"] = "Expr Result",
            ["CoalesceExpr"] = "Args",
            ["MinMaxExpr"] = "Args Op",
            ["SubLink"] = "SubLinkType Testexpr OperName Subselect",
            ["TypeCast"] = "Arg TypeName",
            ["TypeName"] = "Names Typmods Typemod ArrayBounds",
            ["CollateClause"] = "Arg Collname",
            ["GroupingSet"] = "Kind Content",
            ["GroupingFunc"] = "Args",
            ["RowExpr"] = "Args RowFormat",
            ["A_ArrayExpr"] = "Elements ListStart ListEnd",
            ["SQLValueFunction"] = "Op Typmod",
        }.ToDictionary(p => p.Key, p => Words(p.Value), StringComparer.Ordinal);
}
