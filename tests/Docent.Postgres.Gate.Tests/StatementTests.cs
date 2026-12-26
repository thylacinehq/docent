namespace Docent.Postgres.Gate.Tests;

public class StatementTests
{
    [Theory]
    // writes and everything that is not one SELECT
    [InlineData("INSERT INTO public.orders (id) VALUES (1)")]
    [InlineData("UPDATE public.orders SET total = 0")]
    [InlineData("DELETE FROM public.orders")]
    [InlineData("MERGE INTO public.orders o USING public.orders s ON o.id = s.id WHEN MATCHED THEN DELETE")]
    [InlineData("TRUNCATE public.orders")]
    [InlineData("DROP TABLE public.orders")]
    [InlineData("SELECT 1; SELECT 2")]
    [InlineData("SELECT 1; DELETE FROM public.orders")]
    [InlineData("SELECT 1 -- x\n; DROP TABLE public.orders")]
    [InlineData("COPY public.orders TO '/tmp/x'")]
    [InlineData("COPY (SELECT 1) TO PROGRAM 'id'")]
    [InlineData("SET search_path = public")]
    [InlineData("RESET ALL")]
    [InlineData("SHOW server_version")]
    [InlineData("BEGIN")]
    [InlineData("COMMIT")]
    [InlineData("DO $$ BEGIN DELETE FROM public.orders; END $$")]
    [InlineData("CALL public.p()")]
    [InlineData("EXPLAIN ANALYZE DELETE FROM public.orders")]
    [InlineData("EXPLAIN SELECT 1")]
    [InlineData("PREPARE p AS SELECT 1")]
    [InlineData("LOCK TABLE public.orders")]
    [InlineData("NOTIFY x")]
    [InlineData("TABLE pg_authid")]
    [InlineData("SELECT * INTO public.copy FROM public.orders")]
    [InlineData("SELECT * FROM public.orders FOR UPDATE")]
    [InlineData("SELECT * FROM (SELECT * FROM public.orders FOR SHARE) s")]
    [InlineData("")]
    [InlineData("-- nothing")]
    [InlineData("SELEC 1")]
    // writable CTEs, at any depth
    [InlineData("WITH d AS (DELETE FROM public.orders RETURNING *) SELECT * FROM d")]
    [InlineData("WITH d AS (UPDATE public.orders SET total = 0 RETURNING id) SELECT 1")]
    [InlineData("WITH d AS (INSERT INTO public.orders (id) VALUES (1) RETURNING id) SELECT id FROM d")]
    [InlineData("SELECT (WITH d AS (DELETE FROM public.orders RETURNING id) SELECT id FROM d)")]
    [InlineData("SELECT 1 FROM (WITH d AS (DELETE FROM public.orders RETURNING id) SELECT id FROM d) s")]
    [InlineData("SELECT 1 UNION ALL (WITH d AS (DELETE FROM public.orders RETURNING id) SELECT id FROM d)")]
    public void Only_one_read_is_allowed(string sql) => Erp.Rejected(sql);

    [Theory]
    [InlineData("SELECT pg_sleep(10)")]
    [InlineData("SELECT set_config('search_path', 'public', false)")]
    [InlineData("SELECT current_setting('data_directory')")]
    [InlineData("SELECT nextval('public.s')")]
    [InlineData("SELECT setval('public.s', 1)")]
    [InlineData("SELECT pg_terminate_backend(1)")]
    [InlineData("SELECT pg_advisory_lock(1)")]
    [InlineData("SELECT pg_read_file('/etc/passwd')")]
    [InlineData("SELECT lo_import('/etc/passwd')")]
    [InlineData("SELECT lo_unlink(1)")]
    [InlineData("SELECT pg_notify('a', 'b')")]
    [InlineData("SELECT dblink_exec('host=x', 'delete from t')")]
    [InlineData("SELECT query_to_xml('SELECT * FROM hr.payroll', true, true, '')")]
    [InlineData("SELECT table_to_xml('hr.payroll', true, true, '')")]
    [InlineData("SELECT pg_catalog.pg_sleep(1)")]
    [InlineData("SELECT \"pg_sleep\"(1)")]
    [InlineData("SELECT PG_SLEEP(1)")]
    [InlineData("SELECT \"LOWER\"(name) FROM public.customers")]
    [InlineData("SELECT public.lower(name) FROM public.customers")]
    [InlineData("SELECT public.my_function()")]
    [InlineData("SELECT version()")]
    [InlineData("SELECT current_user")]
    [InlineData("SELECT session_user")]
    [InlineData("SELECT current_schema")]
    [InlineData("SELECT system_user")]
    [InlineData("SELECT * FROM pg_sleep(1)")]
    [InlineData("SELECT * FROM generate_series(1, 1000000000)")]
    [InlineData("SELECT * FROM public.orders, LATERAL pg_sleep(1) s")]
    [InlineData("SELECT * FROM ROWS FROM (pg_sleep(1)) s")]
    [InlineData("SELECT repeat('a', 100000000)")]
    [InlineData("SELECT repeat(name, 1000) FROM public.customers")]
    [InlineData("SELECT lpad(name, 1000000000) FROM public.customers")]
    [InlineData("SELECT lpad(name, id * 1000000) FROM public.customers")]
    [InlineData("SELECT sum(*) FROM public.orders")]
    public void Functions_come_from_the_list(string sql) => Erp.Rejected(sql);

    [Theory]
    // search_path: nothing is found by a bare name
    [InlineData("SELECT * FROM orders")]
    [InlineData("SELECT * FROM pg_authid")]
    [InlineData("SELECT * FROM public.orders WHERE id IN (SELECT id FROM orders)")]
    [InlineData("SELECT 1 OPERATOR(public.+) 1")]
    [InlineData("SELECT * FROM public.orders WHERE status OPERATOR(public.=) 'x'")]
    [InlineData("SELECT 'x'::public.mytype")]
    [InlineData("SELECT * FROM public.orders ORDER BY total USING <")]
    // system catalogs
    [InlineData("SELECT * FROM pg_catalog.pg_authid")]
    [InlineData("SELECT * FROM pg_catalog.pg_class")]
    [InlineData("SELECT * FROM information_schema.tables")]
    [InlineData("SELECT * FROM pg_temp.t")]
    [InlineData("SELECT * FROM \"PG_CATALOG\".pg_class")]
    [InlineData("SELECT * FROM otherdb.public.orders")]
    [InlineData("SELECT ctid FROM public.orders")]
    [InlineData("SELECT xmin FROM public.orders")]
    [InlineData("SELECT tableoid FROM public.orders")]
    // casts
    [InlineData("SELECT 'hr.payroll'::regclass")]
    [InlineData("SELECT CAST('pg_authid' AS regclass)")]
    [InlineData("SELECT regclass 'pg_authid'")]
    [InlineData("SELECT 10::oid::regrole")]
    [InlineData("SELECT '1'::regproc")]
    [InlineData("SELECT '{pg_authid}'::regclass[]")]
    [InlineData("SELECT 'a'::char(10000000)")]
    [InlineData("SELECT '1'::xml")]
    [InlineData("SELECT int4('1')")]
    [InlineData("SELECT regclass('pg_authid')")]
    // constructs not listed
    [InlineData("SELECT $1")]
    [InlineData("SELECT * FROM public.orders WHERE id = $1")]
    [InlineData("SELECT * FROM public.orders TABLESAMPLE system (1)")]
    [InlineData("SELECT xmlelement(name x)")]
    [InlineData("SELECT json_object('a': 1)")]
    [InlineData("SELECT * FROM json_table('[]', '$' COLUMNS (a int PATH '$')) t")]
    [InlineData("SELECT (ARRAY[1,2])[1]")]
    [InlineData("SELECT * FROM public.orders o JOIN public.customers c USING (id)")]
    [InlineData("SELECT * FROM public.orders NATURAL JOIN public.customers")]
    [InlineData("SELECT j.id FROM (public.orders o JOIN public.customers c ON true) AS j")]
    [InlineData("SELECT * FROM public.orders AS o(a, b)")]
    public void Unknown_things_are_rejected(string sql) => Erp.Rejected(sql);

    [Theory]
    // text the server could read differently
    [InlineData("SELECT 'a\\' , 1")]
    [InlineData("SELECT 'a\\b'")]
    [InlineData("SELECT U&'d\\0061t'")]
    [InlineData("SELECT * FROM public.U&\"orders\"")]
    [InlineData("SELECT 0x1F")]
    [InlineData("SELECT 1_000")]
    [InlineData("SELECT 1 AS é")]
    [InlineData("SELECT\u00a01")]
    [InlineData("SELECT 1\0; DELETE FROM public.orders")]
    [InlineData("SELECT 1\u000b")]
    public void Ambiguous_text_is_rejected(string sql) => Erp.Rejected(sql);

    // Not InlineData: the test runner replaces a lone surrogate while passing it on.
    [Fact]
    public void Lone_surrogate_is_rejected() => Erp.Rejected("SELECT '" + '\ud800' + "'");

    [Fact]
    public void Hostile_size_and_depth_are_rejected_without_crashing()
    {
        Erp.Rejected("SELECT " + new string('(', 5000) + "1" + new string(')', 5000));
        Erp.Rejected("SELECT 1" + string.Concat(Enumerable.Repeat("+1", 8000)));
        Erp.Rejected("SELECT 1" + string.Concat(Enumerable.Repeat("::int", 8000)));
        Erp.Rejected("SELECT 1" + string.Concat(Enumerable.Repeat(" UNION ALL SELECT 1", 2000)));
        Erp.Rejected("SELECT " + string.Concat(Enumerable.Repeat("NOT ", 10000)) + "true");
        Erp.Rejected("SELECT '" + new string('a', 60_000) + "'");

        var nested = "SELECT 1";
        for (var i = 0; i < 30; i++)
            nested = $"WITH RECURSIVE r{i}(x) AS (({nested}) UNION ALL SELECT x FROM r{i}) SELECT x FROM r{i}";
        Erp.Rejected(nested);

        var doubled = "WITH c0 AS (SELECT * FROM public.orders)";
        for (var i = 1; i < 30; i++) doubled += $", c{i} AS (SELECT a.*, b.* FROM c{i - 1} a, c{i - 1} b)";
        Erp.Rejected(doubled + " SELECT * FROM c29");
    }
}
