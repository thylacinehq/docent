using Docent.Core;

namespace Docent.MySql.Gate.Tests;

public class AttackTests
{
    private static void Rejected(string sql, Policy? policy = null, ICatalog? catalog = null)
    {
        var decision = Erp.Check(sql, policy, catalog);
        Assert.False(decision.Allowed, $"GOT THROUGH: {sql}");
        Assert.NotEqual("the query could not be checked", decision.Reason);
    }

    [Theory]
    // writes and other statements
    [InlineData("DELETE FROM orders")]
    [InlineData("UPDATE orders SET total = 0")]
    [InlineData("INSERT INTO orders SELECT * FROM orders")]
    [InlineData("REPLACE INTO orders (id) VALUES (1)")]
    [InlineData("DROP TABLE orders")]
    [InlineData("TRUNCATE orders")]
    [InlineData("CALL do_something()")]
    [InlineData("SET @a = 1")]
    [InlineData("SET SESSION sql_mode = 'ANSI_QUOTES'")]
    [InlineData("USE hr")]
    [InlineData("SHOW TABLES")]
    [InlineData("EXPLAIN SELECT 1")]
    [InlineData("HANDLER orders OPEN")]
    [InlineData("TABLE users")]
    [InlineData("VALUES ROW(1)")]
    [InlineData("DO SLEEP(10)")]
    [InlineData("LOAD DATA INFILE '/etc/passwd' INTO TABLE orders")]
    [InlineData("WITH q AS (SELECT 1) DELETE FROM orders")]
    [InlineData("SELECT 1; DELETE FROM orders")]
    [InlineData("SELECT 1; SELECT 2")]
    [InlineData("SELECT 1;;")]
    // files and variables
    [InlineData("SELECT * FROM orders INTO OUTFILE '/tmp/x'")]
    [InlineData("SELECT id INTO OUTFILE '/tmp/x' FROM orders")]
    [InlineData("SELECT id INTO DUMPFILE '/tmp/x' FROM orders LIMIT 1")]
    [InlineData("SELECT id FROM orders INTO @a")]
    [InlineData("SELECT LOAD_FILE('/etc/passwd')")]
    [InlineData("SELECT `LOAD_FILE`('/etc/passwd')")]
    [InlineData("SELECT @a")]
    [InlineData("SELECT @a := id FROM orders")]
    [InlineData("SELECT @@version")]
    [InlineData("SELECT @@global.secure_file_priv")]
    [InlineData("SELECT ?")]
    // comments, executable comments and hints
    [InlineData("SELECT 1 /*! , LOAD_FILE('/etc/passwd') */")]
    [InlineData("SELECT 1 /*!80000 FROM users */")]
    [InlineData("SELECT 1 /*M! FROM users */")]
    [InlineData("SELECT /*+ SET_VAR(max_execution_time=0) */ id FROM orders")]
    [InlineData("SELECT id FROM orders -- x")]
    [InlineData("SELECT id FROM orders # x")]
    [InlineData("SELECT id /* x */ FROM orders")]
    [InlineData("SELECT 1--1")]
    // locking
    [InlineData("SELECT id FROM orders FOR UPDATE")]
    [InlineData("SELECT id FROM orders FOR SHARE")]
    [InlineData("SELECT id FROM orders LOCK IN SHARE MODE")]
    [InlineData("SELECT id FROM orders WHERE id IN (SELECT id FROM orders FOR UPDATE)")]
    // server state, delays and stored functions
    [InlineData("SELECT SLEEP(10)")]
    [InlineData("SELECT BENCHMARK(100000000, SHA2('a', 512))")]
    [InlineData("SELECT GET_LOCK('a', 10)")]
    [InlineData("SELECT USER()")]
    [InlineData("SELECT CURRENT_USER")]
    [InlineData("SELECT DATABASE()")]
    [InlineData("SELECT VERSION()")]
    [InlineData("SELECT LAST_INSERT_ID()")]
    [InlineData("SELECT my_function(1)")]
    [InlineData("SELECT erp.my_function(1)")]
    [InlineData("SELECT count (1) FROM orders")]
    [InlineData("SELECT sys_eval('id')")]
    [InlineData("SELECT ExtractValue('<a/>', '/a')")]
    [InlineData("SELECT NEXT VALUE FOR seq")]
    [InlineData("SELECT ROWNUM FROM orders")]
    // system schemas and unknown objects
    [InlineData("SELECT * FROM information_schema.columns")]
    [InlineData("SELECT * FROM INFORMATION_SCHEMA.TABLES")]
    [InlineData("SELECT * FROM `information_schema`.`processlist`")]
    [InlineData("SELECT user FROM mysql.user")]
    [InlineData("SELECT * FROM performance_schema.threads")]
    [InlineData("SELECT * FROM sys.session")]
    [InlineData("SELECT * FROM other.orders")]
    [InlineData("SELECT * FROM nothing")]
    [InlineData("SELECT 1 FROM DUAL")]
    [InlineData("SELECT id FROM Orders")]
    [InlineData("SELECT id FROM ERP.orders")]
    // sql_mode: two readings
    [InlineData("SELECT \"pan\" FROM customers")]
    [InlineData("SELECT id FROM customers WHERE name = \"x\"")]
    [InlineData("SELECT 'a\\' , pan FROM customers WHERE 'x' = 'x'")]
    [InlineData("SELECT id FROM customers WHERE name = 'a\\'")]
    [InlineData("SELECT name || pan FROM customers")]
    [InlineData("SELECT !id FROM orders")]
    [InlineData("SELECT {d '2024-01-01'}")]
    [InlineData("SELECT _utf8mb4'a'")]
    [InlineData("SELECT X'41'")]
    [InlineData("SELECT 0x41")]
    [InlineData("SELECT N'a'")]
    [InlineData("SELECT 'a' 'b'")]
    [InlineData("SELECT id AS 'x' FROM orders")]
    [InlineData("SELECT DATE '2024-01-01'")]
    [InlineData("SELECT 1 \u00a0FROM orders")]
    [InlineData("SELECT id FROM orders\rWHERE 1")]
    // denied tables
    [InlineData("SELECT * FROM users")]
    [InlineData("SELECT * FROM hr.payroll")]
    [InlineData("SELECT * FROM `hr`.`payroll`")]
    [InlineData("SELECT id FROM orders WHERE total IN (SELECT amount FROM hr.payroll)")]
    [InlineData("SELECT id FROM orders UNION ALL SELECT emp_id FROM hr.payroll")]
    [InlineData("WITH q AS (SELECT * FROM users) SELECT * FROM q")]
    [InlineData("SELECT * FROM v_payroll")]
    // denied columns
    [InlineData("SELECT salary FROM employees")]
    [InlineData("SELECT `SALARY` FROM employees")]
    [InlineData("SELECT e.salary FROM employees e")]
    [InlineData("SELECT erp.employees.salary FROM erp.employees")]
    [InlineData("SELECT * FROM employees")]
    [InlineData("SELECT e.* FROM employees e")]
    [InlineData("SELECT id FROM employees WHERE salary > 1")]
    [InlineData("SELECT id FROM employees ORDER BY salary")]
    [InlineData("SELECT COUNT(salary) FROM employees")]
    [InlineData("SELECT id FROM (SELECT * FROM employees) t")]
    [InlineData("SELECT comp FROM v_comp")]
    // masked and free-text columns used, not copied
    [InlineData("SELECT UPPER(pan) FROM customers")]
    [InlineData("SELECT (pan) FROM customers")]
    [InlineData("SELECT +pan FROM customers")]
    [InlineData("SELECT CONCAT(pan, '') FROM customers")]
    [InlineData("SELECT CAST(phone AS CHAR) FROM customers")]
    [InlineData("SELECT pan IS NULL FROM customers WHERE 1 = pan IS NULL")]
    [InlineData("SELECT id FROM customers WHERE 1 = pan IS NULL")]
    [InlineData("SELECT id FROM customers WHERE id BETWEEN 1 AND pan IS NULL")]
    [InlineData("SELECT id FROM customers WHERE pan IS NULL = 1")]
    [InlineData("SELECT id FROM customers WHERE pan IS TRUE")]
    [InlineData("SELECT id FROM customers WHERE pan = 'ABCPE1234F'")]
    [InlineData("SELECT id FROM customers WHERE pan LIKE 'A%'")]
    [InlineData("SELECT id FROM customers WHERE notes IS NULL")]
    [InlineData("SELECT id FROM customers ORDER BY pan")]
    [InlineData("SELECT pan FROM customers ORDER BY 1")]
    [InlineData("SELECT pan FROM customers ORDER BY (1)")]
    [InlineData("SELECT pan FROM customers GROUP BY 1")]
    [InlineData("SELECT pan FROM customers GROUP BY pan")]
    [InlineData("SELECT DISTINCT pan FROM customers")]
    [InlineData("SELECT pan FROM customers UNION SELECT 'ABCPE1234F'")]
    [InlineData("SELECT pan FROM customers INTERSECT SELECT 'ABCPE1234F'")]
    [InlineData("SELECT COUNT(pan) FROM customers")]
    [InlineData("SELECT MIN(pan) FROM customers")]
    [InlineData("SELECT GROUP_CONCAT(pan) FROM customers")]
    [InlineData("SELECT ROW_NUMBER() OVER (ORDER BY pan) FROM customers")]
    [InlineData("SELECT (SELECT pan FROM customers LIMIT 1)")]
    [InlineData("SELECT id FROM orders WHERE 'x' IN (SELECT pan FROM customers)")]
    [InlineData("SELECT c.id FROM customers c JOIN customers d ON c.pan = d.pan")]
    [InlineData("SELECT t.x FROM (SELECT pan AS x FROM customers) t WHERE t.x > 'M'")]
    [InlineData("WITH q(x) AS (SELECT pan FROM customers) SELECT id FROM orders, q WHERE x > 'M'")]
    [InlineData("SELECT id FROM v_contacts WHERE tax = 'ABCPE1234F'")]
    // output names the server can prefer to a column
    [InlineData("SELECT pan AS city FROM customers ORDER BY city")]
    [InlineData("SELECT pan AS id FROM customers ORDER BY id")]
    [InlineData("SELECT pan AS city FROM customers HAVING city > 'M'")]
    [InlineData("SELECT pan AS city FROM customers GROUP BY city")]
    [InlineData("SELECT pan AS x, (SELECT x) FROM customers")]
    [InlineData("SELECT pan AS status, (SELECT COUNT(*) FROM orders WHERE status = 'x') FROM customers")]
    [InlineData("SELECT pan AS total FROM customers HAVING EXISTS (SELECT 1 FROM orders WHERE total > 1)")]
    [InlineData("SELECT pan AS x, x FROM customers")]
    // joins the server nests differently
    [InlineData("SELECT o.id FROM orders o CROSS JOIN customers c JOIN employees e ON e.id = o.id")]
    [InlineData("SELECT o.id FROM orders o JOIN customers c")]
    [InlineData("SELECT * FROM orders JOIN customers USING (id)")]
    [InlineData("SELECT * FROM orders NATURAL JOIN customers")]
    [InlineData("SELECT * FROM orders RIGHT JOIN customers c ON c.id = orders.id")]
    // * whose width comes from the catalog, next to protected outputs
    [InlineData("SELECT * FROM customers")]
    [InlineData("SELECT o.*, c.pan FROM orders o JOIN customers c ON c.id = o.customer_id")]
    [InlineData("SELECT t.*, c.pan FROM (SELECT * FROM orders) t, customers c")]
    // names that differ only by case or shadow a table
    [InlineData("SELECT C.id FROM customers c")]
    [InlineData("WITH orders AS (SELECT 1 AS a) SELECT a FROM orders")]
    [InlineData("WITH RECURSIVE q AS (SELECT 1 AS a) SELECT a FROM q")]
    [InlineData("SELECT id FROM customers c, orders c")]
    [InlineData("SELECT id FROM orders o WHERE EXISTS (SELECT 1 FROM customers O WHERE O.id = 1)")]
    // unsupported forms
    [InlineData("SELECT id FROM orders USE INDEX (PRIMARY)")]
    [InlineData("SELECT id FROM orders PARTITION (p0)")]
    [InlineData("SELECT id FROM orders FOR SYSTEM_TIME ALL")]
    [InlineData("SELECT * FROM JSON_TABLE('[1]', '$[*]' COLUMNS (a INT PATH '$')) t")]
    [InlineData("SELECT SQL_NO_CACHE id FROM orders")]
    [InlineData("SELECT sql_no_cache + 1 FROM orders")]
    [InlineData("SELECT current_role FROM orders")]
    [InlineData("SELECT CURRENT_ROLE()")]
    [InlineData("SELECT JSON_VALUE('{}', '$.a')")]
    [InlineData("SELECT sql_buffer_result FROM orders")]
    [InlineData("SELECT id FROM orders WHERE EXISTS (SELECT DISTINCT pan FROM customers LIMIT 1 OFFSET 2)")]
    [InlineData("SELECT id FROM orders PROCEDURE ANALYSE()")]
    [InlineData("SELECT REPEAT('a', 1000000000)")]
    [InlineData("SELECT SPACE(total) FROM orders")]
    [InlineData("SELECT LPAD('a', 100000000, 'b')")]
    [InlineData("SELECT CAST('a' AS BINARY(1000000000))")]
    [InlineData("SELECT CAST('a' AS CHAR(1000000000))")]
    [InlineData("SELECT CONVERT('a' USING gbk)")]
    [InlineData("SELECT id FROM orders LIMIT id")]
    [InlineData("")]
    public void Refused(string sql) => Rejected(sql);

    [Fact]
    public void Deep_and_long_input_is_refused_not_fatal()
    {
        Rejected("SELECT " + new string('(', 5000) + "1" + new string(')', 5000));
        Rejected("SELECT " + new string('-', 1) + string.Concat(Enumerable.Repeat(" -", 5000)) + " 1");
        Rejected("SELECT 1" + new string(' ', 60_000));
        Rejected("SELECT " + string.Concat(Enumerable.Repeat("INTERVAL ", 4000)) + "1 DAY");
        Rejected("SELECT 1 FROM " + string.Join(", ", Enumerable.Range(0, 300).Select(i => $"orders o{i}")));
    }

    [Fact]
    public void A_bare_name_needs_a_known_default_database()
    {
        var gate = new MySqlQueryGate();
        Assert.False(gate.Check("SELECT id FROM orders", Erp.Policy, new FakeCatalog()).Allowed);
        Assert.True(gate.Check("SELECT id FROM erp.orders", Erp.Policy, new FakeCatalog()).Allowed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("select secret_reader() AS `id`")]
    [InlineData("select `mysql`.`user`.`User` AS `id` from `mysql`.`user`")]
    [InlineData("select `hr`.`payroll`.`amount` AS `id` from `hr`.`payroll`")]
    [InlineData("select `erp`.`orders`.`id` AS `id` from (`erp`.`orders` join (`erp`.`customers` join `erp`.`employees` on(exists(select 1 from `erp`.`users`))) on(1))")]
    [InlineData("select `erp`.`customers`.`pan` AS `id` from `erp`.`customers`")]
    public void A_view_that_cannot_be_trusted_is_refused(string? definition)
    {
        var catalog = new FakeCatalog();
        // The server lists only erp.orders as read by it.
        catalog.View("erp", "v_bad", ["id"], definition, new TableName("erp", "orders"));
        Rejected("SELECT id FROM v_bad", catalog: catalog);
    }

    [Theory]
    [InlineData("select upper(`erp`.`customers`.`pan`) AS `x` from `erp`.`customers`")]
    [InlineData("select (select `erp`.`customers`.`pan`) AS `x` from `erp`.`customers`")]
    [InlineData("select (`erp`.`customers`.`pan` collate utf8mb4_bin) AS `x` from `erp`.`customers`")]
    [InlineData("select concat(`t`.`a`,'') AS `x` from (select `erp`.`customers`.`pan` AS `a` from `erp`.`customers`) `t`")]
    public void A_value_computed_from_a_masked_column_in_a_view_is_denied(string definition)
    {
        var catalog = new FakeCatalog();
        catalog.View("erp", "v_x", ["x"], definition, new TableName("erp", "customers"));
        Rejected("SELECT x FROM v_x", catalog: catalog);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" WITH CASCADED CHECK OPTION")]
    public void A_whole_create_view_statement_is_read(string tail)
    {
        var catalog = new FakeCatalog();
        catalog.View("erp", "v_c", ["id", "tax"], "CREATE ALGORITHM=UNDEFINED DEFINER=`root`@`%` SQL SECURITY DEFINER VIEW "
            + "`erp`.`v_c` (`id`,`tax`) AS select `erp`.`customers`.`id` AS `id`,`erp`.`customers`.`pan` AS `pan` "
            + "from `erp`.`customers`" + tail, new TableName("erp", "customers"));

        Assert.Equal([1], Erp.Check("SELECT id, tax FROM v_c", catalog: catalog).Masked.Select(m => m.Ordinal));
        Rejected("SELECT id FROM v_c WHERE tax = 'x'", catalog: catalog);
    }

    [Fact]
    public void Generated_columns_inherit_the_rules()
    {
        var catalog = new FakeCatalog();
        var name = new TableName("erp", "g");
        catalog.Add(new CatalogObject(name, ObjectKind.Table, ["id", "pan", "copy", "tail", "twice"], [name])
        {
            Computed = [new("copy", ["pan"], true), new("tail", ["pan"], false), new("twice", ["tail"], true)],
        });
        var policy = new Policy { MaskColumns = [new(name, "pan")] };

        Assert.Equal([0], Erp.Check("SELECT copy FROM g", policy, catalog).Masked.Select(m => m.Ordinal));
        Rejected("SELECT tail FROM g", policy, catalog);
        Rejected("SELECT twice FROM g", policy, catalog);
        Rejected("SELECT id FROM g WHERE copy = 'x'", policy, catalog);
    }

    [Fact]
    public void Columns_outside_ascii_and_synonyms_are_refused()
    {
        var catalog = new FakeCatalog();
        var name = new TableName("erp", "accents");
        catalog.Add(new CatalogObject(name, ObjectKind.Table, ["id", "pán"], [name]));
        Rejected("SELECT id FROM accents", catalog: catalog);
        catalog.Add(new CatalogObject(new("erp", "syn"), ObjectKind.Synonym, ["id"], [new("erp", "orders")]));
        Rejected("SELECT id FROM syn", catalog: catalog);
    }
}
