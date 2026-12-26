namespace Docent.MySql.Gate;

/// <summary>
/// A strict subset of SELECT, as MySQL and MariaDB read it. Whatever is not written out here is a syntax
/// error. With view set it also reads the forms the servers write into a stored view body.
/// </summary>
internal sealed class Parser(List<Token> tokens, bool view)
{
    private const int MaxDepth = 40;
    /// <summary>Tables, subqueries in FROM and CTE uses; binding cost grows with them.</summary>
    private const int MaxTableReferences = 256;
    private const int MaxRepeat = 1000;
    private const string Rewrite = "write one SELECT statement, with values inline as constants";

    private int _at;
    private int _depth;
    private int _tables;

    /// <summary>LIMIT or OVER: rows are kept or numbered by their order.</summary>
    public bool ChoosesByOrder { get; private set; }
    /// <summary>GROUP_CONCAT: rows are joined into one value in their order.</summary>
    public bool JoinsRows { get; private set; }

    /// <summary>The tokens from <paramref name="from"/> to here. Only quoted text keeps its case.</summary>
    private string Since(int from) => string.Join(' ', tokens.Skip(from).Take(_at - from)
        .Select(t => t.Kind == Kind.String ? "'" + t.Text + "'" : t.Text.ToUpperInvariant()));

    private Token Peek(int ahead = 0) => tokens[Math.Min(_at + ahead, tokens.Count - 1)];

    private Token Next()
    {
        var token = Peek();
        if (token.Kind != Kind.End) _at++;
        return token;
    }

    private bool Is(string word, int ahead = 0) =>
        Peek(ahead) is { Kind: Kind.Word or Kind.Symbol } t && string.Equals(t.Text, word, StringComparison.OrdinalIgnoreCase);

    private bool Take(string word)
    {
        if (!Is(word)) return false;
        _at++;
        return true;
    }

    private void Expect(string word)
    {
        if (!Take(word)) throw Unexpected($"expected {word}");
    }

    private Rejected Unexpected(string? detail = null)
    {
        var token = Peek();
        var at = token.Kind switch { Kind.End => "the end", Kind.String => "a text value", _ => $"'{token.Text}'" };
        return new Rejected($"could not parse near {at}" + (detail is null ? "" : $": {detail}"));
    }

    private void Deeper()
    {
        if (++_depth > MaxDepth) throw new Rejected("query is nested too deeply");
    }

    // ---- statement and queries ----

    public Statement Statement()
    {
        if (tokens[0].Kind == Kind.End) throw new Rejected("empty query");
        if (!Is("SELECT") && !Is("WITH") && !Is("(")) throw new Rejected($"only SELECT is allowed; {Rewrite}");

        var ctes = new List<Cte>();
        if (Take("WITH"))
        {
            if (Is("RECURSIVE")) throw new Rejected("WITH RECURSIVE is not supported");
            do
            {
                var name = Name();
                var columns = ColumnList();
                Expect("AS");
                Expect("(");
                ctes.Add(new Cte(name, columns, Query()));
                Expect(")");
            } while (Take(","));
        }

        var body = Query();
        Take(";");
        if (Peek().Kind != Kind.End)
        {
            if (Is("FOR") || Is("LOCK")) throw new Rejected("locking reads (FOR UPDATE, FOR SHARE, LOCK IN SHARE MODE) are not allowed");
            if (Is("INTO")) throw Into();
            if (tokens[_at - 1] is { Text: ";" }) throw new Rejected($"exactly one statement is allowed; {Rewrite}");
            throw Unexpected();
        }
        return new Statement(ctes, body);
    }

    private static Rejected Into() => new("INTO (OUTFILE, DUMPFILE or variables) is not allowed");

    private bool StartsQuery(int ahead = 0)
    {
        while (Is("(", ahead)) ahead++;
        return Is("SELECT", ahead) || Is("WITH", ahead);
    }

    private Query Query()
    {
        Deeper();
        var query = Term();
        var operations = 0;
        while (Is("UNION") || Is("EXCEPT") || Is("INTERSECT"))
        {
            if (++operations > 100) throw new Rejected("too many set operations");
            var union = Next().Text.Equals("UNION", StringComparison.OrdinalIgnoreCase);
            var all = Take("ALL");
            if (!all) Take("DISTINCT");
            query = new SetOperation(union && all, query, Term());
        }

        var written = new List<string>();
        var order = OrderBy(written);
        if (order.Count > 0)
        {
            if (query.OrderBy.Count > 0) query = new Parenthesised(query);
            query = query with { OrderBy = order, OrderByWritten = written };
        }
        if (Take("LIMIT"))
        {
            ChoosesByOrder = true;
            Count();
            if (Take(",") || Take("OFFSET")) Count();
        }
        _depth--;
        return query;
    }

    private void Count()
    {
        var token = Next();
        if (token.Kind != Kind.Number || !token.Text.All(char.IsAsciiDigit))
            throw new Rejected("LIMIT and OFFSET need whole numbers");
    }

    private Query Term()
    {
        if (!Take("(")) return Select();
        var inner = Query();
        Expect(")");
        return new Parenthesised(inner);
    }

    private List<Expr> OrderBy(List<string>? written = null)
    {
        var order = new List<Expr>();
        if (!Take("ORDER")) return order;
        Expect("BY");
        do
        {
            var from = _at;
            order.Add(Expression());
            written?.Add(Since(from));
            if (!Take("ASC")) Take("DESC");
        } while (Take(","));
        return order;
    }

    private Select Select()
    {
        Expect("SELECT");
        var distinct = Take("DISTINCT");
        if (!distinct) Take("ALL");

        var items = new List<Item>();
        do items.Add(SelectItem());
        while (Take(","));
        if (Is("INTO")) throw Into();

        var from = new List<Chain>();
        if (Take("FROM"))
        {
            do from.Add(Chain());
            while (Take(","));
        }

        var where = Take("WHERE") ? Expression() : null;
        var group = new List<Expr>();
        var rollup = false;
        if (Take("GROUP"))
        {
            Expect("BY");
            do group.Add(Expression());
            while (Take(","));
            if (Take("WITH"))
            {
                Expect("ROLLUP");
                rollup = true;
            }
        }
        var having = Take("HAVING") ? Expression() : null;
        return new Select(distinct, items, from, where, group, having, rollup);
    }

    private Item SelectItem()
    {
        if (Take("*")) return new Item(null, [], null);

        // name.* and database.name.*
        var one = Is(".", 1) && Is("*", 2);
        var two = Is(".", 1) && Is(".", 3) && Is("*", 4);
        if (one || two)
        {
            var parts = new List<string> { Name() };
            if (two)
            {
                Expect(".");
                parts.Add(Name());
            }
            Expect(".");
            Expect("*");
            return new Item(null, parts, null);
        }

        var start = _at;
        var expression = Expression();
        var written = Since(start);
        return new Item(expression, null, Alias(), written);
    }

    private bool IsName(Token token) =>
        token.Kind == Kind.Quoted || (token.Kind == Kind.Word && !Words.Reserved.Contains(token.Text));

    private string Name()
    {
        if (!IsName(Peek()))
            throw Unexpected(Peek().Kind == Kind.Word ? "this word is reserved; put a name in backticks" : "expected a name");
        return Next().Text;
    }

    private string? Alias()
    {
        if (Take("AS")) return Name();
        return IsName(Peek()) ? Next().Text : null;
    }

    private List<string> ColumnList()
    {
        var names = new List<string>();
        if (!Take("(")) return names;
        do names.Add(Name());
        while (Take(","));
        Expect(")");
        return names;
    }

    // ---- FROM ----

    private Chain Chain()
    {
        var joins = new List<Join>();
        TableFactor(joins);
        var crossed = false;
        while (true)
        {
            var cross = Take("CROSS");
            if (cross) Expect("JOIN");
            else if (Take("LEFT"))
            {
                Take("OUTER");
                Expect("JOIN");
            }
            else if (Take("INNER")) Expect("JOIN");
            else if (!Take("JOIN")) break;

            var before = joins.Count;
            TableFactor(joins);
            if (cross)
            {
                crossed = true;
                continue;
            }
            // "a CROSS JOIN b JOIN c ON p" is nested from the right by the server.
            if (crossed) throw new Rejected("put CROSS JOIN after the joins that have an ON condition");
            if (!Take("ON")) throw Unexpected("every JOIN needs ON (USING and NATURAL are not supported)");
            if (joins.Count != before + 1 && !view) throw Unexpected();
            var on = Expression();
            // A nested join in a view already has its own condition; both must be read.
            joins[^1] = joins[^1] with { On = joins[^1].On is { } inner ? new Node([inner, on]) : on };
        }
        return new Chain(joins);
    }

    private void TableFactor(List<Join> joins)
    {
        if (Is("("))
        {
            if (StartsQuery(1))
            {
                if (++_tables > MaxTableReferences) throw TooManyTables();
                Next();
                var query = Query();
                Expect(")");
                Take("AS");
                var alias = Name();
                joins.Add(new Join(new DerivedTable(query, alias, ColumnList()), null));
                return;
            }

            // Servers store views with parenthesised join trees. Each ON then sees the whole chain so far,
            // which is no less than the server gives it.
            if (!view) throw new Rejected("parenthesised joins are not supported");
            Deeper();
            Next();
            joins.AddRange(Chain().Joins);
            Expect(")");
            _depth--;
            return;
        }

        if (++_tables > MaxTableReferences) throw TooManyTables();
        string? schema = null;
        var name = Name();
        if (Take("."))
        {
            schema = name;
            name = Name();
        }
        if (Is(".")) throw new Rejected("a table name is at most database.table");
        joins.Add(new Join(new NamedTable(schema, name, Alias()), null));
    }

    private static Rejected TooManyTables() =>
        new($"the query has more than {MaxTableReferences} table references; join fewer tables");

    // ---- expressions ----

    private Expr Expression()
    {
        Deeper();
        var parts = new List<Expr>();
        // True where the next operand begins a whole condition: there, and only there, "col IS NULL"
        // cannot be read as "(something col) IS NULL".
        var boundary = true;
        while (true)
        {
            while (Take("NOT")) boundary = true;
            var operand = Operand(out var bare);

            if (boundary && bare && Is("IS") && NullTestEnds())
            {
                Expect("IS");
                Take("NOT");
                Expect("NULL");
                operand = new NullTest((ColumnRef)operand);
            }
            boundary = false;

            var more = new List<Expr> { operand };
            while (Predicate(more)) { }
            parts.AddRange(more);

            if (Take("AND") || Take("OR") || Take("XOR"))
            {
                boundary = true;
                continue;
            }
            if (Take("=") || Take("<=>") || Take("<>") || Take("!=") || Take("<=") || Take(">=") || Take("<") || Take(">"))
            {
                if (Take("ANY") || Take("ALL") || Take("SOME"))
                {
                    Expect("(");
                    parts.Add(new Subquery(Query()));
                    Expect(")");
                    if (!Is("AND") && !Is("OR") && !Is("XOR")) break;
                    Next();
                    boundary = true;
                }
                continue;
            }
            if (Arithmetic()) continue;
            break;
        }
        _depth--;
        return parts.Count == 1 ? parts[0] : new Node(parts);
    }

    private bool NullTestEnds()
    {
        var length = Is("NOT", 1) ? 3 : 2;
        if (!Is("NULL", length - 1)) return false;
        var after = Peek(length);
        return after.Kind == Kind.End
               || new[] { "AND", "OR", "XOR", ")", ",", ";", "GROUP", "HAVING", "ORDER", "LIMIT", "UNION", "THEN",
                       "JOIN", "LEFT", "INNER", "CROSS", "WHERE", "EXCEPT", "INTERSECT" }
                   .Any(w => Is(w, length));
    }

    private bool Arithmetic() =>
        Take("+") || Take("-") || Take("*") || Take("/") || Take("%") || Take("DIV") || Take("MOD");

    /// <summary>Operands joined by arithmetic only, as after LIKE or inside BETWEEN.</summary>
    private Expr Sum()
    {
        var parts = new List<Expr>();
        do parts.Add(Operand(out _));
        while (Arithmetic());
        return parts.Count == 1 ? parts[0] : new Node(parts);
    }

    private bool Predicate(List<Expr> parts)
    {
        if (Take("IS"))
        {
            Take("NOT");
            if (!Take("NULL") && !Take("TRUE") && !Take("FALSE") && !Take("UNKNOWN")) throw Unexpected();
            // The tested value is used, not copied.
            parts.Add(new Literal());
            return true;
        }

        var not = Is("NOT") && (Is("IN", 1) || Is("LIKE", 1) || Is("BETWEEN", 1) || Is("REGEXP", 1) || Is("RLIKE", 1));
        if (not) Next();

        if (Take("IN"))
        {
            Expect("(");
            if (StartsQuery()) parts.Add(new Subquery(Query()));
            else parts.AddRange(List());
            Expect(")");
        }
        else if (Take("BETWEEN"))
        {
            parts.Add(Sum());
            Expect("AND");
            parts.Add(Sum());
        }
        else if (Take("LIKE"))
        {
            parts.Add(Sum());
            if (Take("ESCAPE"))
            {
                if (Peek() is not { Kind: Kind.String, Text.Length: 1 }) throw Unexpected("ESCAPE needs one character");
                Next();
            }
        }
        else if (Take("REGEXP") || Take("RLIKE")) parts.Add(Sum());
        else if (view && Take("COLLATE")) Name();
        else return false;

        parts.Add(new Literal());
        return true;
    }

    private List<Expr> List()
    {
        var list = new List<Expr>();
        do list.Add(Expression());
        while (Take(","));
        return list;
    }

    private Expr Operand(out bool bare)
    {
        bare = false;
        if (Take("-") || Take("+"))
        {
            Deeper();
            var inner = Operand(out _);
            _depth--;
            return new Wrapped(inner);
        }

        var token = Peek();
        switch (token.Kind)
        {
            case Kind.Number:
                Next();
                return new Literal(Integer: token.Text.All(char.IsAsciiDigit) ? token.Text : null);
            case Kind.String:
                Next();
                return new Literal(Text: token.Text);
            case Kind.Symbol when token.Text == "(":
                Next();
                Expr result;
                if (StartsQuery()) result = new Subquery(Query());
                else result = new Wrapped(Expression());
                Expect(")");
                return result;
            case Kind.Word or Kind.Quoted:
                break;
            default:
                throw Unexpected();
        }

        if (token.Kind == Kind.Word)
        {
            if (Take("NULL") || Take("TRUE") || Take("FALSE")) return new Literal();
            if (Take("EXISTS"))
            {
                Expect("(");
                var query = Query();
                Expect(")");
                return new Exists(query);
            }
            if (Take("CASE")) return Case();
            if (Take("INTERVAL")) return Interval();
            if (view && token.Text is "_utf8mb4" or "_utf8mb3" or "_utf8" or "_latin1" && Peek(1).Kind == Kind.String)
            {
                Next();
                return new Literal(Text: Next().Text);
            }
            if (Is("(", 1)) return Function();
            if (Words.Niladic.Contains(token.Text))
            {
                Next();
                return new Literal();
            }
        }

        var parts = new List<string> { Name() };
        while (Is("."))
        {
            if (!Peek().Glued || !Peek(1).Glued) throw Unexpected("write names without spaces around the dot");
            Next();
            parts.Add(Name());
            if (parts.Count > 3) throw new Rejected("unsupported column reference");
        }
        if (Is("(")) throw new Rejected($"function '{string.Join('.', parts)}' is not allowed");
        bare = true;
        return new ColumnRef(parts);
    }

    private Expr Case()
    {
        Deeper();
        var parts = new List<Expr>();
        if (!Is("WHEN")) parts.Add(Expression());
        if (!Is("WHEN")) throw Unexpected("expected WHEN");
        while (Take("WHEN"))
        {
            parts.Add(Expression());
            Expect("THEN");
            parts.Add(Expression());
        }
        if (Take("ELSE")) parts.Add(Expression());
        Expect("END");
        _depth--;
        return new Node(parts);
    }

    private Expr Interval()
    {
        // INTERVAL(...) is also a function.
        if (Is("(")) throw Unexpected("write INTERVAL 1 DAY without parentheses");
        Deeper();
        var amount = Sum();
        Unit();
        _depth--;
        return new Node([amount]);
    }

    private void Unit()
    {
        if (Peek().Kind != Kind.Word || !Words.Units.Contains(Peek().Text)) throw Unexpected("expected a unit such as DAY or MONTH");
        Next();
    }

    private Expr Function()
    {
        var name = Next().Text.ToUpperInvariant();
        // With a space, the server may look for a stored function of the same name instead.
        if (!Peek().Glued) throw new Rejected($"write '{name}(' without a space before the parenthesis");
        if (!Words.Functions.Contains(name)) throw new Rejected($"function '{name}' is not allowed");
        Expect("(");
        Deeper();
        var args = new List<Expr>();
        switch (name)
        {
            case "CAST":
                args.Add(Expression());
                Expect("AS");
                Type();
                break;
            case "CONVERT":
                args.Add(Expression());
                if (Take("USING"))
                {
                    if (!Take("utf8mb4") && !(view && (Take("utf8mb3") || Take("utf8") || Take("latin1"))))
                        throw Unexpected("only CONVERT(... USING utf8mb4)");
                }
                else
                {
                    Expect(",");
                    Type();
                }
                break;
            case "EXTRACT":
                Unit();
                Expect("FROM");
                args.Add(Expression());
                break;
            case "TRIM":
                var sided = Take("LEADING") || Take("TRAILING") || Take("BOTH");
                if (!Is("FROM")) args.Add(Expression());
                if (Take("FROM")) args.Add(Expression());
                else if (sided) throw Unexpected("expected FROM");
                break;
            case "SUBSTRING" or "SUBSTR" or "MID":
                args.Add(Expression());
                if (Take("FROM"))
                {
                    args.Add(Expression());
                    if (Take("FOR")) args.Add(Expression());
                }
                else
                {
                    Expect(",");
                    args.AddRange(List());
                }
                break;
            case "POSITION":
                args.Add(Sum());
                Expect("IN");
                args.Add(Expression());
                break;
            case "TIMESTAMPDIFF" or "TIMESTAMPADD":
                Unit();
                Expect(",");
                args.AddRange(List());
                break;
            case "COUNT":
                if (Take("*")) break;
                Take("DISTINCT");
                args.AddRange(List());
                break;
            case "GROUP_CONCAT":
                JoinsRows = true;
                Take("DISTINCT");
                args.AddRange(List());
                args.AddRange(OrderBy());
                if (Take("SEPARATOR"))
                {
                    if (Peek().Kind != Kind.String) throw Unexpected("SEPARATOR needs text");
                    Next();
                }
                break;
            case "SUM" or "AVG" or "MIN" or "MAX":
                Take("DISTINCT");
                args.Add(Expression());
                break;
            default:
                if (!Is(")")) args.AddRange(List());
                break;
        }
        Expect(")");
        CheckSize(name, args);

        if (Take("OVER"))
        {
            ChoosesByOrder = true;
            if (!Words.Windowed.Contains(name)) throw new Rejected($"{name} cannot be used with OVER");
            Window(args);
        }
        _depth--;
        return new Node(args);
    }

    /// <summary>One call could otherwise build gigabytes on the server.</summary>
    private void CheckSize(string name, List<Expr> args)
    {
        if (view || name is not ("REPEAT" or "SPACE" or "LPAD" or "RPAD")) return;
        var count = name switch { "SPACE" => 0, _ => 1 };
        if (args.Count <= count || args[count] is not Literal { Integer: { } text }
            || !int.TryParse(text, out var size) || size > MaxRepeat
            || (name == "REPEAT" && args[0] is not Literal { Text.Length: <= 100 }))
            throw new Rejected($"{name} needs a short literal text and a literal count up to {MaxRepeat}");
    }

    private void Window(List<Expr> args)
    {
        if (!Take("(")) throw Unexpected("named windows are not supported");
        if (Take("PARTITION"))
        {
            Expect("BY");
            args.AddRange(List());
        }
        args.AddRange(OrderBy());
        if (Take("ROWS") || Take("RANGE"))
        {
            if (Take("BETWEEN"))
            {
                Frame();
                Expect("AND");
                Frame();
            }
            else Frame();
        }
        Expect(")");
    }

    private void Frame()
    {
        if (Take("CURRENT"))
        {
            Expect("ROW");
            return;
        }
        if (!Take("UNBOUNDED")) Count();
        if (!Take("PRECEDING") && !Take("FOLLOWING")) throw Unexpected();
    }

    private void Type()
    {
        if (Take("SIGNED") || Take("UNSIGNED"))
        {
            if (!Take("INTEGER")) Take("INT");
        }
        else if (Take("CHAR"))
        {
            if (Take("("))
            {
                var token = Next();
                if (!int.TryParse(token.Text, out var size) || size > 4000) throw new Rejected("CHAR(n) is limited to 4000");
                Expect(")");
            }
            if (Take("CHARSET") || (Take("CHARACTER") && Take("SET")))
            {
                if (!Take("utf8mb4") && !(view && (Take("utf8mb3") || Take("utf8") || Take("latin1"))))
                    throw Unexpected("only the utf8mb4 character set");
            }
        }
        else if (Take("DECIMAL"))
        {
            if (Take("("))
            {
                Count();
                if (Take(",")) Count();
                Expect(")");
            }
        }
        else if (Take("DATETIME") || Take("TIME"))
        {
            if (Take("("))
            {
                Count();
                Expect(")");
            }
        }
        else if (!Take("DATE") && !Take("DOUBLE") && !Take("FLOAT"))
            throw Unexpected("unsupported type");
    }
}
