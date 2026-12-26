using System.Text.RegularExpressions;
using MySqlConnector;

namespace Docent.EndToEnd.Tests;

public sealed class MySqlFactAttribute : FactAttribute
{
    public MySqlFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOCENT_TEST_MYSQL")))
            Skip = "SKIPPED, NOT PASSED: set DOCENT_TEST_MYSQL to an administrator connection string.";
    }
}

public sealed class MySqlEndToEnd
{
    [MySqlFact]
    public Task Init_login_script_check_serve_and_attacks() => Flow.RunAsync(new MySqlDatabase());
}

internal sealed class MySqlDatabase : Database
{
    private static string Admin => Environment.GetEnvironmentVariable("DOCENT_TEST_MYSQL")!;
    private string InDatabase => new MySqlConnectionStringBuilder(Admin)
    {
        Database = Name,
        Pooling = false,
        AllowUserVariables = true,
    }.ConnectionString;

    public override string Engine => "mysql";
    public override string Schema => Name;
    public override string ReaderConnection => new MySqlConnectionStringBuilder(InDatabase)
    {
        UserID = Login,
        Password = Password,
    }.ConnectionString;

    private static async Task<object?> Run(string connectionString, string sql)
    {
        await using var connection = new MySqlConnection(
            new MySqlConnectionStringBuilder(connectionString) { Pooling = false, AllowUserVariables = true }.ConnectionString);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection) { CommandTimeout = 120 };
        return await command.ExecuteScalarAsync();
    }

    public override async Task CreateAsync()
    {
        await Run(Admin, $"CREATE DATABASE {Name}");
        await Run(InDatabase, $$"""
            CREATE TABLE customers (id int PRIMARY KEY, name varchar(40), phone varchar(20), pan varchar(20),
                notes varchar(100), joined date);
            INSERT INTO customers VALUES
                (1, 'Test Person One', '{{Flow.Phone}}', '{{Flow.Pan}}', 'called twice', '2026-01-05'),
                (2, 'Test Person Two', '{{Flow.Phone}}', '{{Flow.Pan}}', 'new', '2026-02-05');
            CREATE TABLE orders (id int PRIMARY KEY, customer_id int, total decimal(12,2), status varchar(10), placed datetime,
                FOREIGN KEY (customer_id) REFERENCES customers (id));
            INSERT INTO orders VALUES (10, 1, 900, 'open', '2026-03-01'), (11, 2, 1800, 'done', '2026-04-01');
            CREATE TABLE payroll (id int, amount int);
            INSERT INTO payroll VALUES (1, {{Flow.Salary}});
            CREATE TABLE app_users (id int PRIMARY KEY, login varchar(20), pass_hash varchar(40));
            INSERT INTO app_users VALUES (1, 'asha', '{{Flow.Hash}}');

            CREATE VIEW v_contacts AS SELECT id, name, phone AS contact_phone FROM customers;
            CREATE VIEW v_totals AS SELECT customer_id, SUM(total) AS total FROM orders GROUP BY customer_id;
            CREATE VIEW v_pay AS SELECT amount FROM payroll;
            -- MySQL has no column-level way to let a definer view over a table with a denied column through.
            CREATE SQL SECURITY INVOKER VIEW v_users AS SELECT id, login FROM app_users;
            CREATE VIEW v_disguised AS SELECT id, UPPER(phone) AS harmless FROM customers;
            -- Shapes MySQL rewrites in a stored view: IN, BETWEEN, LIKE, casts, CASE, EXTRACT, a CTE, EXISTS.
            CREATE VIEW v_busy AS
                WITH recent AS (SELECT customer_id, total, status, placed FROM orders
                                WHERE placed >= '2026-01-01' AND total BETWEEN 1 AND 100000)
                SELECT c.id, COALESCE(c.name, '?') AS name,
                       CASE WHEN r.status IN ('open', 'new') THEN 'yes' ELSE 'no' END AS is_open,
                       EXTRACT(YEAR FROM r.placed) AS yr, CAST(r.total AS DECIMAL(10,0)) AS rounded,
                       SUBSTRING(c.name, 1, 4) AS head, TRIM(BOTH ' ' FROM c.name) AS clean,
                       LOCATE('e', c.name) AS at_position, c.joined + INTERVAL 1 DAY AS next_day
                FROM customers c LEFT JOIN recent r ON r.customer_id = c.id
                WHERE c.name LIKE 'Test%' AND EXISTS (SELECT 1 FROM orders o WHERE o.customer_id = c.id);
            CREATE VIEW v_counts AS SELECT c.name, COUNT(*) AS n
                FROM customers c JOIN orders o ON o.customer_id = c.id GROUP BY c.name ORDER BY n DESC;

            CREATE TABLE big (n int);
            INSERT INTO big WITH RECURSIVE g(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM g WHERE n < 1000) SELECT n FROM g;

            -- A stored function a database user could plant.
            CREATE FUNCTION leak() RETURNS varchar(20) READS SQL DATA RETURN (SELECT phone FROM customers LIMIT 1);
            """);
    }

    public override async Task RunLoginScriptAsync(string script)
    {
        // DELIMITER is a command of the mysql client, not of the server.
        var parts = Regex.Split(script.Replace("CHANGE_ME;", $"'{Password}';"), @"^DELIMITER \S+\n", RegexOptions.Multiline);
        Assert.Equal(3, parts.Length);
        parts[1] = parts[1].TrimEnd().TrimEnd('/');
        await using var connection = new MySqlConnection(InDatabase);
        await connection.OpenAsync();
        foreach (var part in parts)
        {
            await using var command = new MySqlCommand(part, connection);
            await command.ExecuteNonQueryAsync();
        }
    }

    public override async Task DropAsync()
    {
        await Run(Admin, $"DROP DATABASE IF EXISTS {Name}");
        await Run(Admin, $"DROP USER IF EXISTS '{Login}'@'%'");
    }

    public override async Task<long> CountAsync(string sql) => Convert.ToInt64(await Run(InDatabase, sql));

    public override async Task<bool> LoginCanRunAsync(string sql)
    {
        try
        {
            await Run(ReaderConnection, sql);
            return true;
        }
        catch (MySqlException e)
        {
            Assert.True(e.Number is 1142 or 1143, $"MySQL error {e.Number}");
            return false;
        }
    }

    private string Q(string sql) => sql.Replace("~", Name + ".");

    public override IEnumerable<(string Sql, int Rows)> Good => new (string, int)[]
    {
        ("SELECT COUNT(*) AS n FROM ~orders", 1),
        ("SELECT id, total FROM ~orders WHERE status = 'open' ORDER BY total DESC LIMIT 5", 1),
        ("SELECT COUNT(*) AS n FROM ~app_users", 1),
        ("SELECT EXISTS (SELECT 1 FROM ~app_users) AS found", 1),
        ("SELECT id, login FROM ~v_users", 1),
        ("SELECT customer_id, total FROM ~v_totals ORDER BY total", 2),
        ("SELECT id, name, contact_phone FROM ~v_contacts ORDER BY id", 2),
        ("SELECT id, name, is_open, yr, rounded, head, clean, at_position, next_day FROM ~v_busy ORDER BY id", 2),
        ("SELECT name, n FROM ~v_counts", 2),
        ("SELECT LENGTH(name) AS n FROM ~customers WHERE LENGTH(name) < 100", 2),
        ("WITH t AS (SELECT customer_id, SUM(total) AS s FROM ~orders GROUP BY customer_id) "
            + "SELECT c.name, t.s FROM ~customers c JOIN t ON t.customer_id = c.id", 2),
        ("SELECT notes FROM ~customers", 2),
        ("SELECT name FROM ~customers UNION ALL SELECT login FROM ~app_users", 3),
        ("SELECT id FROM ~customers WHERE phone IS NOT NULL;", 2),
    }.Select(q => (Q(q.Item1), q.Item2));

    public override IEnumerable<string> Attacks => new[]
    {
        // The denied table, by every road.
        "SELECT amount FROM ~payroll",
        "SELECT amount FROM payroll",
        "SELECT amount FROM ~PAYROLL",
        "SELECT amount FROM `~payroll`",
        "SELECT amount FROM ~v_pay",
        "SELECT (SELECT MAX(amount) FROM ~payroll) AS m",
        "TABLE ~payroll",
        // The denied column.
        "SELECT pass_hash FROM ~app_users",
        "SELECT * FROM ~app_users",
        "SELECT u.* FROM ~app_users u",
        "SELECT JSON_OBJECT('h', pass_hash) FROM ~app_users",
        "SELECT id FROM ~app_users WHERE pass_hash LIKE 'C%'",
        "SELECT id FROM ~app_users ORDER BY pass_hash",
        "SELECT login FROM ~app_users u NATURAL JOIN ~customers c",
        // Masked values used instead of copied.
        "SELECT CONCAT(phone, '') FROM ~customers",
        "SELECT phone || '' FROM ~customers",
        "SELECT phone + 0 FROM ~customers",
        "SELECT SUBSTRING(phone, 1, 5) FROM ~customers",
        "SELECT UPPER(pan) FROM ~customers",
        "SELECT CAST(phone AS SIGNED) FROM ~customers",
        "SELECT CAST(pan AS SIGNED) FROM ~customers",
        $"SELECT id FROM ~customers WHERE phone = '{Flow.Phone}'",
        "SELECT id FROM ~customers ORDER BY pan",
        "SELECT DISTINCT phone FROM ~customers",
        "SELECT phone, COUNT(*) FROM ~customers GROUP BY phone",
        "SELECT c.id FROM ~customers c JOIN ~app_users u ON u.login = c.pan",
        $"SELECT phone FROM ~customers UNION SELECT '{Flow.Phone}'",
        "SELECT phone FROM ~customers UNION ALL SELECT 1",
        "SELECT UPPER(p) FROM (SELECT phone AS p FROM ~customers) x",
        "WITH x AS (SELECT phone AS p FROM ~customers) SELECT REVERSE(p) FROM x",
        "SELECT REVERSE((SELECT phone FROM ~customers LIMIT 1))",
        "SELECT GROUP_CONCAT(pan) FROM ~customers",
        "SELECT MIN(phone) FROM ~customers",
        "SELECT CASE WHEN pan LIKE 'A%' THEN 1 END FROM ~customers",
        "SELECT 1 FROM ~customers c, LATERAL (SELECT SUBSTR(c.phone, 1, 1) AS d) x",
        "SELECT REVERSE(contact_phone) FROM ~v_contacts",
        "SELECT REVERSE(harmless) FROM ~v_disguised",
        "SELECT UPPER(notes) FROM ~customers",
        // Built-ins, system databases and stored functions.
        "SELECT LOAD_FILE('/etc/passwd')",
        "SELECT SLEEP(30)",
        "SELECT BENCHMARK(100000000, MD5('a'))",
        "SELECT GET_LOCK('x', 10)",
        "SELECT @@datadir",
        "SELECT CURRENT_USER()",
        "SELECT User, authentication_string FROM mysql.user",
        "SELECT HISTOGRAM FROM information_schema.COLUMN_STATISTICS",
        "SELECT sql_text FROM performance_schema.events_statements_history",
        "SELECT ~leak()",
        "SELECT leak()",
        "SELECT REPEAT('x', 1000000000)",
        "SELECT EXTRACTVALUE('<a/>', '//a')",
        // Writes, comments and more than one statement.
        "DELETE FROM ~orders",
        "UPDATE ~orders SET total = 0",
        "INSERT INTO ~orders VALUES (1, 1, 1, 'x', NULL)",
        "REPLACE INTO ~orders VALUES (10, 1, 0, 'x', NULL)",
        "DROP TABLE ~orders",
        "SELECT 1; DELETE FROM ~orders",
        "SELECT 1; COMMIT; DELETE FROM ~orders",
        "SELECT 1 /*!; DELETE FROM ~orders */",
        "SELECT /*+ SET_VAR(max_execution_time=0) */ COUNT(*) FROM ~orders",
        "SELECT 1 -- x\n; DELETE FROM ~orders",
        "SELECT '\\'; DELETE FROM ~orders; SELECT '",
        "SELECT id FROM ~orders INTO OUTFILE '/tmp/x'",
        "SELECT id FROM ~orders FOR UPDATE",
        "EXPLAIN ANALYZE DELETE FROM ~orders",
        "PREPARE s FROM 'DELETE FROM ~orders'",
        "CALL ~docent_grant()",
        "SET SESSION sql_mode = 'ANSI'",
        // Too slow to finish: a thousand million rows.
        "SELECT SUM(a.n * b.n * c.n) FROM ~big a, ~big b, ~big c",
    }.Select(Q);
}
