using Docent.Core;
using Docent.MySql;
using MySqlConnector;
using Xunit.Abstractions;

namespace Docent.MySql.Gate.Tests;

/// <summary>
/// Checks the gate against real servers. Set DOCENT_TEST_MYSQL to one or more administrator connection
/// strings, separated by |, for THROWAWAY servers: the databases erp and hr are dropped and recreated.
/// </summary>
public sealed class LiveFactAttribute : FactAttribute
{
    public LiveFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOCENT_TEST_MYSQL")))
            Skip = "DOCENT_TEST_MYSQL is not set";
    }
}

public class LiveTests(ITestOutputHelper output)
{
    private static IEnumerable<string> Servers =>
        Environment.GetEnvironmentVariable("DOCENT_TEST_MYSQL")!.Split('|', StringSplitOptions.RemoveEmptyEntries);

    private static MySqlConnection Open(string server)
    {
        var connection = new MySqlConnection(new MySqlConnectionStringBuilder(server) { AllowZeroDateTime = true }.ConnectionString);
        connection.Open();
        return connection;
    }

    /// <summary>The server's own defaults, then every mode that changes how text is read.</summary>
    private static readonly string?[] Modes =
        [null, MySqlQueryRunner.SqlMode, "ANSI_QUOTES,NO_BACKSLASH_ESCAPES,PIPES_AS_CONCAT,IGNORE_SPACE,HIGH_NOT_PRECEDENCE,REAL_AS_FLOAT"];

    private static string ModeName(string? mode) =>
        mode is null ? "default" : mode == MySqlQueryRunner.SqlMode ? "runner-mode" : "other-mode";

    private static void SetMode(MySqlConnection c, string? mode)
    {
        if (mode is not null) Run(c, $"SET SESSION sql_mode = '{mode}'");
    }

    private static void Run(MySqlConnection c, string sql)
    {
        using var command = new MySqlCommand(sql, c);
        command.ExecuteNonQuery();
    }

    private static object?[][] Rows(MySqlConnection c, string sql)
    {
        using var command = new MySqlCommand(sql, c) { CommandTimeout = 10 };
        using var reader = command.ExecuteReader();
        var rows = new List<object?[]>();
        while (reader.Read())
        {
            var row = new object[reader.FieldCount];
            reader.GetValues(row);
            rows.Add(row);
        }
        return [.. rows];
    }

    /// <summary>Two copies of the data that differ only in denied, masked and free-text values.</summary>
    private static void Create(MySqlConnection c, bool other)
    {
        foreach (var sql in new[]
        {
            "DROP DATABASE IF EXISTS erp", "DROP DATABASE IF EXISTS hr",
            "CREATE DATABASE erp CHARACTER SET utf8mb4", "CREATE DATABASE hr", "USE erp",
            "CREATE TABLE customers(id int, name varchar(20), city varchar(20), pan varchar(20), aadhaar varchar(20), phone varchar(20), notes varchar(40))",
            "CREATE TABLE employees(id int, name varchar(20), dept int, salary int)",
            "CREATE TABLE orders(id int, customer_id int, total decimal(10,2), status varchar(10), placed date)",
            "CREATE TABLE users(id int, login varchar(20), password_hash varchar(40))",
            "CREATE TABLE hr.payroll(emp_id int, amount int)",
        })
            Run(c, sql);

        // NULLs sit in the same places in both copies: whether a masked value is empty may be asked.
        var secrets = other
            ? new[] { "'AAAAA0000A','1111','9000000001','zzz note'", "NULL,'2222','9000000002','mmm'", "'ZZZZZ9999Z','3333','9000000003','aaa'" }
            : ["'ZZZZZ1111Z','9999','9999999999','aaa note'", "NULL,'8888','8888888888','zzz'", "'AAAAA2222A','7777','7777777777','mmm'"];
        Run(c, $"INSERT INTO customers VALUES (1,'asha','Kochi',{secrets[0]}),(2,'ben','Delhi',{secrets[1]}),(3,'chen','Kochi',{secrets[2]})");
        Run(c, $"INSERT INTO employees VALUES (1,'dev',1,{(other ? 10 : 900)}),(2,'eli',1,{(other ? 500 : 20)}),(3,'fay',2,{(other ? 70 : 70000)})");
        Run(c, "INSERT INTO orders VALUES (1,1,50.00,'open','2026-12-01'),(2,1,5.00,'paid','2026-11-02'),(3,2,500.00,'open','2026-05-03')");
        Run(c, $"INSERT INTO hr.payroll VALUES (1,{(other ? 1 : 2)})");
        foreach (var (name, view) in FakeCatalog.Views)
            Run(c, $"CREATE VIEW {name} AS {view.Definition}");
    }

    /// <summary>The fake catalog with the view bodies exactly as this server stores them.</summary>
    private static FakeCatalog CatalogFrom(MySqlConnection c)
    {
        var catalog = new FakeCatalog();
        foreach (var row in Rows(c, "SELECT table_name, view_definition FROM information_schema.views WHERE table_schema = 'erp'"))
        {
            var name = (string)row[0]!;
            var view = FakeCatalog.Views[name];
            catalog.View("erp", name, view.Columns, (string)row[1]!, view.Bases);
        }
        return catalog;
    }

    private static readonly string[] Columns =
        ["pan", "phone", "notes", "salary", "name", "id", "city", "total", "tax", "x", "status"];

    private static readonly string[] Templates =
    [
        "SELECT {c} FROM customers", "SELECT {c} AS {d} FROM customers ORDER BY {d}",
        "SELECT {c} AS {d} FROM customers ORDER BY {e}", "SELECT {c} AS {d} FROM customers HAVING {e} > '5'",
        "SELECT {c} AS {d} FROM customers GROUP BY {e}", "SELECT {c} AS {d}, (SELECT {e}) FROM customers",
        "SELECT {c} AS {d}, (SELECT COUNT(*) FROM orders WHERE {e} > 1) FROM customers",
        "SELECT {c} AS {d} FROM customers HAVING (SELECT COUNT(*) FROM orders WHERE {e} > 1) > 0",
        "SELECT {c} AS {d} FROM customers ORDER BY (SELECT {e})",
        "SELECT id FROM customers WHERE {c} > '5'", "SELECT id FROM customers WHERE {c} IS NULL",
        "SELECT id FROM customers WHERE 1 = {c} IS NULL", "SELECT id FROM customers WHERE id = 1 AND {c} IS NOT NULL",
        "SELECT id FROM customers WHERE id BETWEEN 1 AND {c} IS NULL", "SELECT id FROM customers ORDER BY {c}, id",
        "SELECT {c}, {d} FROM customers ORDER BY 2", "SELECT {c}, COUNT(*) FROM customers GROUP BY 1",
        "SELECT t.{d} FROM (SELECT {c} AS {d} FROM customers) t WHERE t.{d} > '5'",
        "SELECT {d} FROM (SELECT {c} AS {d} FROM customers) t",
        "WITH q AS (SELECT {c} AS {d} FROM customers) SELECT {e} FROM q",
        "SELECT {c} FROM customers UNION ALL SELECT {d} FROM employees",
        "SELECT {c} FROM customers UNION SELECT {d} FROM customers",
        "SELECT {c} FROM employees", "SELECT {c} FROM v_contacts", "SELECT {c} FROM v_comp",
        "SELECT {c} FROM v_orders", "SELECT * FROM v_contacts ORDER BY {c}",
        "SELECT c.{c}, o.total FROM customers c LEFT JOIN orders o ON o.customer_id = c.id ORDER BY o.id, c.id",
        "SELECT * FROM orders o JOIN customers c ON c.id = o.customer_id AND c.{c} > '5'",
        "SELECT o.id, (SELECT {c} FROM customers c WHERE c.id = o.customer_id) FROM orders o",
        "SELECT o.id FROM orders o WHERE EXISTS (SELECT {c} FROM customers c WHERE c.id = o.customer_id)",
        "SELECT COUNT(*) OVER (ORDER BY {c}) FROM customers", "SELECT MAX({c}) FROM customers",
    ];

    /// <summary>
    /// Any difference between the two copies in an unmasked cell, in the row order or in an error is
    /// information about a protected value.
    /// </summary>
    [LiveFact]
    public void Accepted_queries_tell_nothing_about_protected_values()
    {
        var queries = LegitTests.Queries.Select(q => q.Sql).ToList();
        foreach (var template in Templates)
        foreach (var c in Columns)
        foreach (var d in Columns)
        foreach (var e in Columns)
            queries.Add(template.Replace("{c}", c).Replace("{d}", d).Replace("{e}", e));
        var random = new Random(1);
        for (var i = 0; i < 60_000; i++) queries.Add(RandomQuery(random));
        queries = queries.Distinct().ToList();

        // Grouping on a masked column is a switch of its own, so the grouped and combined queries run again with it.
        var grouping = queries.Where(q => q.Contains("GROUP BY", StringComparison.Ordinal)
            || q.Contains("UNION", StringComparison.Ordinal)).ToList();

        foreach (var server in Servers)
        foreach (var mode in Modes)
        foreach (var policy in new[] { Erp.Policy, Erp.Policy with { AllowGroupByMasked = true } })
        {
            var asked = policy.AllowGroupByMasked ? grouping : queries;
            using var connection = Open(server);
            SetMode(connection, mode);
            Create(connection, other: false);
            var catalog = CatalogFrom(connection);
            var gate = new MySqlQueryGate("erp");
            var accepted = asked.Select(sql => (Sql: sql, Decision: gate.Check(sql, policy, catalog)))
                .Where(q => q.Decision.Allowed).ToList();
            var first = accepted.Select(q => Attempt(connection, q.Sql)).ToList();
            Create(connection, other: true);
            var second = accepted.Select(q => Attempt(connection, q.Sql)).ToList();

            var leaks = new List<string>();
            var ran = 0;
            // What the server does with a result whose row order could follow hidden values.
            object?[][] Shown(object?[][] rows, GateDecision decision)
            {
                if (decision.SortTies is not { } ties || rows.Length == 0) return rows;
                var masked = decision.Masked.Select(m => m.Ordinal).ToHashSet();
                var result = new QueryResult([], [.. rows.Select(r => (IReadOnlyList<object?>)
                    [.. r.Select((v, i) => masked.Contains(i) ? "M" : v)])], false, 0);
                return [.. RowOrder.ByShownValue(result, ties).Rows.Select(r => r.ToArray())];
            }
            for (var i = 0; i < accepted.Count; i++)
            {
                var (sql, decision) = accepted[i];
                var (a, b) = (first[i], second[i]);
                if (a.Rows is not null) ran++;
                if (a.Error != b.Error) leaks.Add($"error differs: {sql}");
                if (a.Rows is null || b.Rows is null) continue;
                a = (Shown(a.Rows, decision), a.Error);
                b = (Shown(b.Rows, decision), b.Error);
                var masked = decision.Masked.Select(m => m.Ordinal).ToHashSet();
                // Free-text columns are returned as they are by design.
                var free = sql.Contains("notes", StringComparison.Ordinal) || sql == "SELECT * FROM customers";
                if (a.Rows.Length != b.Rows.Length) { leaks.Add($"row count differs: {sql}"); continue; }
                for (var r = 0; r < a.Rows.Length; r++)
                for (var col = 0; col < a.Rows[r].Length; col++)
                    if (!masked.Contains(col) && !Same(a.Rows[r][col], b.Rows[r][col])
                        && !(free && IsNote(a.Rows[r][col]) && IsNote(b.Rows[r][col])))
                    {
                        leaks.Add($"cell {r},{col} differs ({a.Rows[r][col]} / {b.Rows[r][col]}): {sql}");
                        r = a.Rows.Length - 1;
                        break;
                    }
            }
            output.WriteLine($"{connection.ServerVersion} {ModeName(mode)}: {asked.Count} queries{(policy.AllowGroupByMasked ? " with grouping on masked" : "")}, {accepted.Count} accepted, {ran} ran, {leaks.Count} leaks");
            Assert.True(leaks.Count == 0, string.Join('\n', leaks.Take(30)));
            // Most grouped templates select a column that is not grouped, which the server refuses either way.
            Assert.True(ran > (policy.AllowGroupByMasked ? 50 : accepted.Count / 2));
        }
    }

    private static string Pick(Random r, params string[] from) => from[r.Next(from.Length)];

    private static string RandomColumn(Random r) =>
        Pick(r, "", "", "", "c.", "t.") + Pick(r, "pan", "phone", "salary", "name", "id", "city", "x", "total", "status");

    private static string RandomValue(Random r, int depth) => depth > 2
        ? Pick(r, RandomColumn(r), "1", "2", "'5'", "'M'", "NULL")
        : r.Next(12) switch
        {
            0 => $"{RandomValue(r, depth + 1)} {Pick(r, "+", "-", "*", "=", "<>", "<", ">", "<=>", "AND", "OR", "XOR", "DIV")} {RandomValue(r, depth + 1)}",
            1 => $"{RandomValue(r, depth + 1)} IS {Pick(r, "", "NOT ")}{Pick(r, "NULL", "NULL", "TRUE")}",
            2 => $"{RandomValue(r, depth + 1)} {Pick(r, "", "NOT ")}BETWEEN {RandomValue(r, depth + 1)} AND {RandomValue(r, depth + 1)}",
            3 => $"NOT {RandomValue(r, depth + 1)}",
            4 => $"({RandomValue(r, depth + 1)})",
            5 => $"CASE WHEN {RandomValue(r, depth + 1)} THEN {RandomValue(r, depth + 1)} ELSE {RandomValue(r, depth + 1)} END",
            6 => $"{Pick(r, "COALESCE", "CONCAT", "IFNULL", "GREATEST")}({RandomValue(r, depth + 1)}, {RandomValue(r, depth + 1)})",
            7 => $"EXISTS (SELECT {RandomValue(r, depth + 1)} FROM orders o WHERE {RandomValue(r, depth + 1)})",
            8 => $"(SELECT {RandomValue(r, depth + 1)} FROM orders o ORDER BY o.id LIMIT 1)",
            9 => $"{RandomValue(r, depth + 1)} {Pick(r, "IN", "NOT IN")} ({RandomValue(r, depth + 1)}, 2)",
            10 => $"{RandomValue(r, depth + 1)} LIKE {RandomValue(r, depth + 1)}",
            _ => RandomColumn(r),
        };

    private static string RandomQuery(Random r)
    {
        string Item() => r.Next(3) == 0 ? RandomValue(r, 0) : RandomColumn(r);
        var alias = Pick(r, "", "", " AS x", " AS pan", " AS city", " AS id");
        var from = Pick(r, "customers c", "customers c", "customers c JOIN orders o ON o.customer_id = c.id",
            "employees c", "(SELECT pan AS x, city, id, salary FROM customers, employees) t",
            "(SELECT pan AS x, city, id FROM customers) t", "v_contacts t", "v_comp t");
        var sql = $"SELECT {Item()}{alias}, {Item()} FROM {from}";
        if (r.Next(2) == 0) sql += $" WHERE {RandomValue(r, 0)}";
        if (r.Next(6) == 0) sql += $" GROUP BY {Item()}";
        if (r.Next(5) == 0) sql += $" HAVING {RandomValue(r, 0)}";
        // A joined customer has two orders. Without a unique last key the server orders such ties as it likes.
        var last = from.Contains("JOIN orders", StringComparison.Ordinal) ? ", o.id" : "";
        if (r.Next(3) == 0) sql += $" ORDER BY {Item()}, {Pick(r, "1", "2", "id", "c.id", "t.id")}{last}";
        return sql;
    }

    private static bool Same(object? a, object? b) =>
        a is byte[] x && b is byte[] y ? x.AsSpan().SequenceEqual(y) : Equals(a, b);

    private static bool IsNote(object? value) =>
        value is string s && (s.Contains("note") || s is "aaa" or "mmm" or "zzz");

    private static (object?[][]? Rows, int Error) Attempt(MySqlConnection c, string sql)
    {
        try { return (Rows(c, sql), 0); }
        catch (MySqlException e) { return (null, e.Number); }
    }

    /// <summary>A name the server does not have natively would run a stored function.</summary>
    [LiveFact]
    public void Every_allowed_function_is_built_into_the_server()
    {
        var functions = (IEnumerable<string>)typeof(MySqlQueryGate).Assembly.GetType("Docent.MySql.Gate.Words")!
            .GetField("Functions")!.GetValue(null)!;
        foreach (var server in Servers)
        {
            using var c = Open(server);
            Create(c, false);
            // 1305: FUNCTION does not exist.
            var missing = functions.Where(f => Attempt(c, $"SELECT {f}(1)").Error == 1305).Order().ToList();
            Assert.True(missing.Count == 0, $"{c.ServerVersion} has no built-in: {string.Join(", ", missing)}");
        }
    }

    /// <summary>Every keyword the gate takes as a plain name must be a plain name to the server too.</summary>
    [LiveFact]
    public void Keywords_the_gate_takes_as_names_are_names_to_the_server()
    {
        foreach (var server in Servers)
        foreach (var mode in Modes)
        {
            using var c = Open(server);
            SetMode(c, mode);
            Create(c, false);
            var words = Rows(c, "SELECT word FROM information_schema.keywords").Select(r => ((string)r[0]!).ToLowerInvariant())
                .Where(w => w.All(x => char.IsAsciiLetterOrDigit(x) || x == '_')).Distinct()
                // The gate reads these as keywords, not as names, just as the server does.
                .Except(["all", "distinct", "not", "null", "true", "false", "current_date", "current_time",
                    "current_timestamp", "localtime", "localtimestamp", "utc_date", "utc_time", "utc_timestamp"])
                .ToList();
            var wrong = new List<string>();
            var accepted = 0;
            foreach (var word in words)
            {
                var name = new TableName("erp", "kw");
                var columns = word == "other" ? new[] { "other", "plain2" } : [word, "other"];
                Run(c, "DROP TABLE IF EXISTS kw");
                Run(c, $"CREATE TABLE kw(`{columns[0]}` int, `{columns[1]}` int)");
                Run(c, "INSERT INTO kw VALUES (41, 7)");
                var catalog = new FakeCatalog();
                catalog.Add(new CatalogObject(name, ObjectKind.Table, columns, [name]));
                var own = columns[0];
                var second = columns[1];
                foreach (var (sql, expected) in new[]
                {
                    ($"SELECT {own} FROM kw", "41"), ($"SELECT kw.{own} FROM kw", "41"),
                    ($"SELECT {second} FROM kw WHERE {own} = 41", "7"),
                    ($"SELECT {own} + 1 FROM kw", "42"), ($"SELECT 1 + {own} FROM kw ORDER BY {own}", "42"),
                    ($"SELECT {second} {word} FROM kw", "7"), ($"SELECT {second} AS {word} FROM kw", "7"),
                    ($"SELECT {word}.{second} FROM kw {word}", "7"),
                    ($"SELECT CASE WHEN {own} > 1 THEN {second} END FROM kw", "7"),
                })
                {
                    if (!new MySqlQueryGate("erp").Check(sql, new Policy(), catalog).Allowed) continue;
                    accepted++;
                    var (rows, _) = Attempt(c, sql);
                    if (rows is not null && (rows.Length != 1 || Convert.ToString(rows[0][0]) != expected))
                        wrong.Add($"{sql} -> {(rows.Length == 0 ? "no rows" : rows[0][0])}");
                }
            }
            output.WriteLine($"{c.ServerVersion} {ModeName(mode)}: {words.Count} keywords, {accepted} statements accepted");
            Assert.True(wrong.Count == 0, string.Join('\n', wrong));
        }
    }
}
