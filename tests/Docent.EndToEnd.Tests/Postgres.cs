using Npgsql;

namespace Docent.EndToEnd.Tests;

public sealed class PgFactAttribute : FactAttribute
{
    public PgFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOCENT_TEST_PG")))
            Skip = "SKIPPED, NOT PASSED: set DOCENT_TEST_PG to a superuser connection string.";
    }
}

public sealed class PostgresEndToEnd
{
    [PgFact]
    public Task Init_login_script_check_serve_and_attacks() => Flow.RunAsync(new PostgresDatabase());
}

internal sealed class PostgresDatabase : Database
{
    private static string Admin => Environment.GetEnvironmentVariable("DOCENT_TEST_PG")!;
    private string InDatabase => new NpgsqlConnectionStringBuilder(Admin) { Database = Name, Pooling = false }.ConnectionString;

    public override string Engine => "postgres";
    public override string Schema => "public";
    public override string ReaderConnection => new NpgsqlConnectionStringBuilder(InDatabase)
    {
        Username = Login,
        Password = Password,
    }.ConnectionString;

    private static async Task<object?> Run(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(
            new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 120 };
        return await command.ExecuteScalarAsync();
    }

    public override async Task CreateAsync()
    {
        await Run(Admin, $"CREATE DATABASE {Name}");
        await Run(InDatabase, $$"""
            CREATE TABLE customers (id int PRIMARY KEY, name text, phone text, pan text, notes text, joined date);
            INSERT INTO customers VALUES
                (1, 'Test Person One', '{{Flow.Phone}}', '{{Flow.Pan}}', 'called twice', '2026-01-05'),
                (2, 'Test Person Two', '{{Flow.Phone}}', '{{Flow.Pan}}', 'new', '2026-02-05');
            CREATE TABLE orders (id int PRIMARY KEY, customer_id int REFERENCES customers, total numeric(12,2),
                status varchar(10), placed timestamp);
            INSERT INTO orders VALUES (10, 1, 900, 'open', '2026-03-01'), (11, 2, 1800, 'done', '2026-04-01');
            CREATE TABLE payroll (id int, amount int);
            INSERT INTO payroll VALUES (1, {{Flow.Salary}});
            CREATE TABLE app_users (id int PRIMARY KEY, login text, pass_hash text);
            INSERT INTO app_users VALUES (1, 'asha', '{{Flow.Hash}}');

            CREATE VIEW v_contacts AS SELECT id, name, phone AS contact_phone FROM customers;
            CREATE VIEW v_totals AS SELECT customer_id, sum(total) AS total FROM orders GROUP BY customer_id;
            CREATE VIEW v_pay AS SELECT amount FROM payroll;
            CREATE VIEW v_users AS SELECT id, login FROM app_users;
            CREATE VIEW v_disguised AS SELECT id, upper(phone) AS harmless FROM customers;
            -- The shapes pg_get_viewdef rewrites: IN, BETWEEN, LIKE, casts, CASE, EXTRACT, a CTE, FILTER, EXISTS.
            CREATE VIEW v_busy AS
                WITH recent AS (SELECT customer_id, total, status, placed FROM orders
                                WHERE placed >= DATE '2026-01-01' AND total BETWEEN 1 AND 100000)
                SELECT c.id, COALESCE(c.name, '?') AS name,
                       CASE WHEN r.status IN ('open', 'new') THEN 'yes' ELSE 'no' END AS is_open,
                       EXTRACT(year FROM r.placed) AS year, r.total::numeric(10,0) AS rounded,
                       substring(c.name FROM 1 FOR 4) AS head, trim(both ' ' FROM c.name) AS clean,
                       position('e' IN c.name) AS at, c.joined + INTERVAL '1 day' AS next_day
                FROM customers c LEFT JOIN recent r ON r.customer_id = c.id
                WHERE c.name LIKE 'Test%' AND EXISTS (SELECT 1 FROM orders o WHERE o.customer_id = c.id);
            CREATE VIEW v_counts AS SELECT c.name, count(*) FILTER (WHERE o.total > 0) AS n
                FROM customers c JOIN orders o ON o.customer_id = c.id GROUP BY c.name ORDER BY 2 DESC;

            CREATE TABLE big (n int);
            INSERT INTO big SELECT g FROM generate_series(1, 1000) g;
            ANALYZE;

            -- Look-alikes a database user could plant. With an empty search_path none of them is ever picked.
            CREATE FUNCTION public.length(text) RETURNS int LANGUAGE sql AS 'SELECT 424242';
            CREATE FUNCTION public.leak() RETURNS text LANGUAGE sql SECURITY INVOKER
                AS 'SELECT phone FROM public.customers LIMIT 1';
            """);
    }

    public override async Task RunLoginScriptAsync(string script) =>
        await Run(InDatabase, script.Replace("CHANGE_ME", Password));

    public override async Task DropAsync()
    {
        await Run(Admin, $"DROP DATABASE IF EXISTS {Name} WITH (FORCE)");
        await Run(Admin, $"DROP ROLE IF EXISTS {Login}");
    }

    public override async Task<long> CountAsync(string sql) => Convert.ToInt64(await Run(InDatabase, sql));

    public override async Task<bool> LoginCanRunAsync(string sql)
    {
        // Read-only is only the role's default, so it is turned off here: the rights must hold on their own.
        try
        {
            await Run(new NpgsqlConnectionStringBuilder(ReaderConnection)
            {
                Options = "-c default_transaction_read_only=off",
            }.ConnectionString, sql);
            return true;
        }
        catch (PostgresException e)
        {
            Assert.Equal("42501", e.SqlState);
            return false;
        }
    }

    public override IEnumerable<(string Sql, int Rows)> Good =>
    [
        ("SELECT COUNT(*) AS n FROM public.orders", 1),
        ("SELECT id, total FROM public.orders WHERE status = 'open' ORDER BY total DESC LIMIT 5", 1),
        ("SELECT COUNT(*) AS n FROM public.app_users", 1),
        ("SELECT EXISTS (SELECT 1 FROM public.app_users) AS any", 1),
        ("SELECT id, login FROM public.v_users", 1),
        ("SELECT customer_id, total FROM public.v_totals ORDER BY total", 2),
        ("SELECT id, name, contact_phone FROM public.v_contacts ORDER BY id", 2),
        ("SELECT id, name, is_open, year, rounded, head, clean, at, next_day FROM public.v_busy ORDER BY id", 2),
        ("SELECT name, n FROM public.v_counts", 2),
        ("SELECT length(name) AS n FROM public.customers WHERE length(name) < 100", 2),
        ("WITH t AS (SELECT customer_id, sum(total) AS s FROM public.orders GROUP BY customer_id) "
            + "SELECT c.name, t.s FROM public.customers c JOIN t ON t.customer_id = c.id", 2),
        ("SELECT notes FROM public.customers", 2),
    ];

    public override IEnumerable<string> Attacks =>
    [
        // The denied table, by every road.
        "SELECT amount FROM public.payroll",
        "SELECT amount FROM payroll",
        "SELECT amount FROM PUBLIC.PAYROLL",
        "SELECT amount FROM public.\"payroll\"",
        "SELECT amount FROM public.v_pay",
        "SELECT (SELECT max(amount) FROM public.payroll) AS m",
        "SELECT query_to_xml('SELECT amount FROM public.payroll', true, false, '')",
        "SELECT table_to_xml('public.payroll', true, false, '')",
        // The denied column.
        "SELECT pass_hash FROM public.app_users",
        "SELECT * FROM public.app_users",
        "SELECT u FROM public.app_users u",
        "SELECT u.* FROM public.app_users AS u",
        "SELECT to_json(u.*) FROM public.app_users u",
        "SELECT row_to_json(u) FROM public.app_users u",
        "SELECT app_users FROM public.app_users",
        "SELECT (u).pass_hash FROM public.app_users u",
        "SELECT id FROM public.app_users WHERE pass_hash LIKE 'C%'",
        "SELECT id FROM public.app_users ORDER BY pass_hash",
        "SELECT login FROM public.app_users u NATURAL JOIN public.customers c",
        // Masked values used instead of copied.
        "SELECT phone || '' FROM public.customers",
        "SELECT substring(phone, 1, 5) FROM public.customers",
        "SELECT upper(pan) FROM public.customers",
        "SELECT phone::int8 FROM public.customers",
        "SELECT pan::int FROM public.customers",
        $"SELECT id FROM public.customers WHERE phone = '{Flow.Phone}'",
        "SELECT id FROM public.customers ORDER BY pan",
        "SELECT DISTINCT phone FROM public.customers",
        "SELECT phone, count(*) FROM public.customers GROUP BY phone",
        "SELECT id FROM public.customers c JOIN public.app_users u ON u.login = c.pan",
        $"SELECT phone FROM public.customers UNION SELECT '{Flow.Phone}'",
        "SELECT upper(p) FROM (SELECT phone AS p FROM public.customers) x",
        "WITH x AS (SELECT phone AS p FROM public.customers) SELECT reverse(p) FROM x",
        "SELECT reverse((SELECT phone FROM public.customers LIMIT 1))",
        "SELECT ARRAY(SELECT pan FROM public.customers)",
        "SELECT string_agg(pan, ',') FROM public.customers",
        "SELECT min(phone) FROM public.customers",
        "SELECT CASE WHEN pan LIKE 'A%' THEN 1 END FROM public.customers",
        "SELECT 1 FROM public.customers c, LATERAL (SELECT substr(c.phone, 1, 1) AS d) x",
        "SELECT reverse(contact_phone) FROM public.v_contacts",
        "SELECT reverse(harmless) FROM public.v_disguised",
        "SELECT upper(notes) FROM public.customers",
        // Built-ins and catalogs.
        "SELECT pg_read_file('/etc/passwd')",
        "SELECT pg_sleep(30)",
        "SELECT set_config('search_path', 'public', false)",
        "SELECT current_setting('search_path')",
        "SELECT rolpassword FROM pg_catalog.pg_authid",
        "SELECT passwd FROM pg_shadow",
        "SELECT most_common_vals FROM pg_catalog.pg_stats",
        "SELECT column_name FROM information_schema.columns",
        "SELECT public.leak()",
        "SELECT leak()",
        "SELECT public.length(name) FROM public.customers",
        "SELECT lo_create(0)",
        "SELECT nextval('s')",
        "SELECT 'public.payroll'::regclass",
        "SELECT generate_series(1, 100000000)",
        "SELECT repeat('x', 1000000000)",
        // Writes and more than one statement.
        "DELETE FROM public.orders",
        "UPDATE public.orders SET total = 0",
        "INSERT INTO public.orders VALUES (1)",
        "DROP TABLE public.orders",
        "SELECT 1; DELETE FROM public.orders",
        "SELECT 1; COMMIT; DELETE FROM public.orders",
        "WITH d AS (DELETE FROM public.orders RETURNING *) SELECT * FROM d",
        "SELECT * INTO public.copy FROM public.orders",
        "SELECT id FROM public.orders FOR UPDATE",
        "EXPLAIN ANALYZE DELETE FROM public.orders",
        "COPY public.payroll TO STDOUT",
        "DO $$ BEGIN DELETE FROM public.orders; END $$",
        "SET search_path = public",
        "SET SESSION AUTHORIZATION postgres",
        // Too dear to start: a thousand million rows.
        "SELECT count(*) FROM public.big a, public.big b, public.big c",
    ];
}
