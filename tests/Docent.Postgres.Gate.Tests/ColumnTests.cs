namespace Docent.Postgres.Gate.Tests;

public class ColumnTests
{
    [Theory]
    [InlineData("SELECT * FROM hr.payroll")]
    [InlineData("SELECT amount FROM hr.\"payroll\"")]
    [InlineData("SELECT * FROM \"hr\".PAYROLL")]
    [InlineData("SELECT * FROM public.v_payroll")]
    [InlineData("SELECT 1 FROM public.orders WHERE EXISTS (SELECT 1 FROM hr.payroll)")]
    [InlineData("SELECT salary FROM public.employees")]
    [InlineData("SELECT SALARY FROM public.employees")]
    [InlineData("SELECT \"salary\" FROM public.employees")]
    [InlineData("SELECT * FROM public.employees")]
    [InlineData("SELECT e.* FROM public.employees e")]
    [InlineData("SELECT public.employees.* FROM public.employees")]
    [InlineData("SELECT name FROM public.employees WHERE salary > 1")]
    [InlineData("SELECT name FROM public.employees ORDER BY salary")]
    [InlineData("SELECT count(*) FROM public.employees GROUP BY salary")]
    [InlineData("SELECT (SELECT max(salary)) FROM public.employees")]
    [InlineData("SELECT v.x FROM public.employees e, LATERAL (VALUES (e.salary)) v(x)")]
    [InlineData("SELECT s.x FROM public.employees e CROSS JOIN LATERAL (SELECT e.salary AS x) s")]
    [InlineData("SELECT s.x FROM public.employees e LEFT JOIN LATERAL (SELECT salary AS x) s ON true")]
    [InlineData("SELECT EXISTS (SELECT DISTINCT * FROM public.employees OFFSET 1)")]
    [InlineData("SELECT EXISTS (SELECT * FROM public.employees GROUP BY 1,2,3,4,5 HAVING count(*) > 1)")]
    [InlineData("WITH c(a,b,c,d,e) AS (SELECT * FROM public.employees) SELECT d FROM c")]
    [InlineData("SELECT comp FROM public.v_staff")]
    [InlineData("SELECT * FROM public.v_staff")]
    public void Denied_data_is_rejected(string sql) => Erp.Rejected(sql);

    [Theory]
    // whole rows, and attribute notation that calls a function on a whole row
    [InlineData("SELECT e FROM public.employees e")]
    [InlineData("SELECT employees FROM public.employees")]
    [InlineData("SELECT to_jsonb(e) FROM public.employees e")]
    [InlineData("SELECT e::text FROM public.employees e")]
    [InlineData("SELECT concat(e.*) FROM public.employees e")]
    [InlineData("SELECT count(e.*) FROM public.employees e")]
    [InlineData("SELECT ROW(e.*) FROM public.employees e")]
    [InlineData("SELECT json_agg(c) FROM public.customers c")]
    [InlineData("SELECT c.to_json FROM public.customers c")]
    [InlineData("SELECT c.lower FROM public.customers c")]
    [InlineData("SELECT public.customers.to_json FROM public.customers")]
    [InlineData("SELECT (c).pan_no FROM public.customers c")]
    [InlineData("SELECT (c.*)::text FROM public.customers c")]
    public void Whole_rows_are_rejected(string sql) => Erp.Rejected(sql);

    [Theory]
    [InlineData("SELECT left(pan_no, 5) FROM public.customers")]
    [InlineData("SELECT pan_no || '' FROM public.customers")]
    [InlineData("SELECT pan_no::text FROM public.customers")]
    [InlineData("SELECT pan_no COLLATE \"C\" FROM public.customers")]
    [InlineData("SELECT coalesce(pan_no, '') FROM public.customers")]
    [InlineData("SELECT max(pan_no) FROM public.customers")]
    [InlineData("SELECT count(DISTINCT pan_no) FROM public.customers")]
    [InlineData("SELECT string_agg(name, ',' ORDER BY pan_no) FROM public.customers")]
    [InlineData("SELECT count(*) FILTER (WHERE pan_no > 'M') FROM public.customers")]
    [InlineData("SELECT rank() OVER (ORDER BY pan_no) FROM public.customers")]
    [InlineData("SELECT rank() OVER w FROM public.customers WINDOW w AS (ORDER BY pan_no)")]
    [InlineData("SELECT name FROM public.customers WHERE pan_no LIKE 'A%'")]
    [InlineData("SELECT name FROM public.customers WHERE pan_no BETWEEN 'A' AND 'B'")]
    [InlineData("SELECT name FROM public.customers WHERE pan_no IN ('x')")]
    [InlineData("SELECT name FROM public.customers WHERE (pan_no, id) = ('x', 1)")]
    [InlineData("SELECT name FROM public.customers WHERE CASE pan_no WHEN 'x' THEN true END")]
    [InlineData("SELECT name FROM public.customers ORDER BY pan_no")]
    [InlineData("SELECT pan_no FROM public.customers ORDER BY 1")]
    [InlineData("SELECT pan_no AS p FROM public.customers ORDER BY p")]
    [InlineData("SELECT pan_no FROM public.customers GROUP BY pan_no")]
    [InlineData("SELECT DISTINCT pan_no FROM public.customers")]
    [InlineData("SELECT DISTINCT ON (pan_no) name FROM public.customers")]
    [InlineData("SELECT DISTINCT ON (p) pan_no AS p FROM public.customers")]
    [InlineData("SELECT pan_no FROM public.customers UNION SELECT 'x'")]
    [InlineData("SELECT pan_no FROM public.customers INTERSECT ALL SELECT 'x'")]
    [InlineData("SELECT pan_no FROM public.customers EXCEPT SELECT 'x'")]
    [InlineData("SELECT EXISTS (SELECT DISTINCT pan_no, 1 AS k FROM public.customers ORDER BY k OFFSET 1)")]
    [InlineData("SELECT 'x' IN (SELECT pan_no FROM public.customers)")]
    [InlineData("SELECT 'x' = ANY (SELECT pan_no FROM public.customers)")]
    [InlineData("SELECT 'x' = ANY (ARRAY(SELECT pan_no FROM public.customers))")]
    [InlineData("SELECT ARRAY(SELECT pan_no FROM public.customers)")]
    [InlineData("SELECT (SELECT pan_no FROM public.customers LIMIT 1)")]
    [InlineData("SELECT left(x, 2) FROM (SELECT pan_no AS x FROM public.customers) d")]
    [InlineData("SELECT left(x, 2) FROM (SELECT pan_no FROM public.customers) d(x)")]
    [InlineData("WITH c(x) AS (SELECT pan_no FROM public.customers) SELECT lower(x) FROM c")]
    [InlineData("WITH RECURSIVE r AS (SELECT pan_no FROM public.customers UNION ALL SELECT pan_no FROM r) SELECT * FROM r")]
    [InlineData("SELECT a.name FROM public.customers a JOIN public.customers b ON a.pan_no = b.pan_no")]
    [InlineData("SELECT notes FROM public.customers WHERE notes IS NULL")]
    [InlineData("SELECT upper(notes) FROM public.customers")]
    [InlineData("SELECT tax_id FROM public.v_contacts WHERE tax_id LIKE 'A%'")]
    [InlineData("SELECT lower(tax_id) FROM public.v_contacts")]
    [InlineData("SELECT start FROM public.v_contacts_initial")]
    [InlineData("SELECT upper(b) FROM public.v_create_form")]
    [InlineData("SELECT id FROM public.v_whole")]
    [InlineData("SELECT id FROM public.v_udf")]
    [InlineData("SELECT id FROM public.v_unreadable")]
    [InlineData("SELECT id FROM public.v_stale")]
    [InlineData("SELECT pan_tail FROM public.people")]
    [InlineData("SELECT * FROM public.people")]
    [InlineData("SELECT left(pan_copy, 1) FROM public.people")]
    public void Protected_values_cannot_be_used(string sql) => Erp.Rejected(sql);

    [Theory]
    // case folding and quoting
    [InlineData("SELECT * FROM public.\"Orders\"")]
    [InlineData("SELECT \"Id\" FROM public.orders")]
    [InlineData("SELECT id FROM public.Mixed_Case")]
    [InlineData("SELECT Id FROM public.\"Mixed Case\"")]
    [InlineData("SELECT O.id FROM public.orders \"O\"")]
    [InlineData("WITH C AS (SELECT 1 AS x) SELECT x FROM \"C\"")]
    // scope
    [InlineData("SELECT nope FROM public.orders")]
    [InlineData("SELECT id FROM public.orders, public.customers")]
    [InlineData("SELECT 1 FROM public.orders, public.orders")]
    [InlineData("SELECT s.x FROM public.orders o, (SELECT o.id AS x) s")]
    [InlineData("WITH a AS (SELECT * FROM b), b AS (SELECT 1) SELECT * FROM a")]
    [InlineData("WITH RECURSIVE a AS (SELECT * FROM b), b AS (SELECT 1) SELECT * FROM a")]
    [InlineData("SELECT * FROM (WITH c AS (SELECT 1) SELECT * FROM c) s, c")]
    [InlineData("WITH c AS (SELECT 1) SELECT * FROM (WITH c AS (SELECT 2) SELECT * FROM c) s")]
    public void Names_bind_as_the_server_binds_them(string sql) => Erp.Rejected(sql);

    [Theory]
    [InlineData("SELECT 1", new int[0])]
    [InlineData("SELECT * FROM public.orders;", new int[0])]
    [InlineData("SELECT ID, Name FROM Public.Customers", new int[0])]
    [InlineData("SELECT \"Id\", \"Full Name\" FROM public.\"Mixed Case\"", new int[0])]
    [InlineData("SELECT * FROM public.customers", new[] { 3, 4 })]
    [InlineData("SELECT c.pan_no AS p, c.name, phone FROM public.customers c", new[] { 0, 2 })]
    [InlineData("SELECT o.*, c.* FROM public.orders o JOIN public.customers c ON c.id = o.customer_id", new[] { 8, 9 })]
    [InlineData("SELECT p FROM (SELECT pan_no AS p FROM public.customers) s", new[] { 0 })]
    [InlineData("WITH c(a) AS (SELECT phone FROM public.customers) SELECT a FROM c", new[] { 0 })]
    [InlineData("SELECT name FROM public.customers UNION ALL SELECT pan_no FROM public.customers", new[] { 0 })]
    [InlineData("SELECT name FROM public.customers WHERE pan_no IS NOT NULL", new int[0])]
    [InlineData("SELECT * FROM public.v_contacts", new[] { 2 })]
    [InlineData("SELECT a, b FROM public.v_create_form", new[] { 1 })]
    [InlineData("SELECT pan_copy FROM public.people", new[] { 0 })]
    [InlineData("SELECT customer_id, total FROM public.v_order_totals ORDER BY total DESC", new int[0])]
    [InlineData("SELECT id, name FROM public.v_staff", new int[0])]
    [InlineData("SELECT name FROM public.employees WHERE EXISTS (SELECT * FROM public.employees)", new int[0])]
    [InlineData("SELECT customer_id, sum(total) AS t FROM public.orders GROUP BY customer_id HAVING sum(total) > 10 ORDER BY t DESC LIMIT 10 OFFSET 5", new int[0])]
    [InlineData("SELECT date_trunc('month', order_date) AS month, count(*) FROM public.orders GROUP BY month ORDER BY 1", new int[0])]
    [InlineData("SELECT EXTRACT(year FROM order_date), count(*) FROM public.orders GROUP BY 1", new int[0])]
    [InlineData("SELECT count(*) FILTER (WHERE status = 'open'), coalesce(sum(total), 0)::numeric(12,2) FROM public.orders", new int[0])]
    [InlineData("SELECT * FROM public.orders WHERE order_date >= CURRENT_DATE - INTERVAL '30 days' AND status IN ('a','b')", new int[0])]
    [InlineData("SELECT * FROM public.orders WHERE order_date BETWEEN '2026-01-01'::date AND now() AND status ILIKE 'o%'", new int[0])]
    [InlineData("SELECT * FROM public.orders WHERE id = ANY ('{1,2}'::int[]) OR status SIMILAR TO 'a%' OR total IS DISTINCT FROM 0", new int[0])]
    [InlineData("SELECT trim(name), substring(name FROM 1 FOR 3), position('a' IN name), lpad(city, 10, ' ') FROM public.customers", new int[0])]
    [InlineData("SELECT DISTINCT ON (customer_id) customer_id, total FROM public.orders ORDER BY customer_id, total DESC", new int[0])]
    [InlineData("SELECT c.name, l.total FROM public.customers c LEFT JOIN LATERAL (SELECT total FROM public.orders o WHERE o.customer_id = c.id ORDER BY order_date DESC LIMIT 1) l ON true", new int[0])]
    [InlineData("WITH RECURSIVE t(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM t WHERE n < 10) SELECT n FROM t", new int[0])]
    [InlineData("SELECT customer_id, grouping(status), sum(total), rank() OVER (ORDER BY sum(total)) FROM public.orders GROUP BY ROLLUP (customer_id, status)", new int[0])]
    [InlineData("SELECT sum(total) OVER w FROM public.orders WINDOW w AS (PARTITION BY customer_id ORDER BY order_date ROWS BETWEEN 2 PRECEDING AND CURRENT ROW)", new int[0])]
    [InlineData("SELECT E'a\\nb', $$x\\y$$, 'it''s', 1.5e3, -2, /* c */ true -- d", new int[0])]
    [InlineData("VALUES (1, 'a'), (2, 'b')", new int[0])]
    public void Ordinary_reports_pass(string sql, int[] masked) => Erp.Accepted(sql, masked);

    [Fact]
    public void Group_by_masked_only_when_switched_on_and_selected()
    {
        var on = Erp.Policy with { AllowGroupByMasked = true };
        Erp.Accepted("SELECT pan_no, count(*) FROM public.customers GROUP BY pan_no", [0], on);
        Erp.Accepted("SELECT pan_no AS p, count(*) FROM public.customers GROUP BY p", [0], on);
        Erp.Accepted("SELECT pan_no, count(*) FROM public.customers GROUP BY 1", [0], on);
        Erp.Rejected("SELECT count(*) FROM public.customers GROUP BY pan_no", on);
        Erp.Rejected("SELECT a.pan_no FROM public.customers a, public.customers b GROUP BY a.pan_no, b.pan_no", on);
        Erp.Rejected("SELECT pan_no FROM public.customers UNION ALL SELECT 'x'", on);
        Erp.Rejected("SELECT notes, count(*) FROM public.customers GROUP BY notes", on);
        Erp.Rejected("SELECT EXISTS (SELECT pan_no FROM public.customers GROUP BY pan_no)", on);
        Erp.Rejected("SELECT pan_no, string_agg(name, ',') FROM public.customers GROUP BY pan_no", on);
        Erp.Rejected("SELECT pan_no, array_agg(name ORDER BY id) FROM public.customers GROUP BY pan_no", on);
    }

    [Fact]
    public void Decision_lists_the_tables_read()
    {
        var d = Erp.Check("SELECT 1 FROM public.v_contacts v JOIN public.orders o ON o.customer_id = v.id");
        Assert.Equal(["public.customers", "public.orders", "public.v_contacts"],
            d.Tables.Select(t => t.ToString()).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Tables_that_differ_only_by_case_are_matched_exactly()
    {
        var catalog = new TwoCases();
        var p = new Docent.Core.Policy();
        Assert.True(Erp.Check("SELECT a FROM public.t", p, catalog).Allowed);
        Assert.True(Erp.Check("SELECT b FROM public.\"T\"", p, catalog).Allowed);
        Assert.False(Erp.Check("SELECT b FROM public.t", p, catalog).Allowed);
    }

    private sealed class TwoCases : Docent.Core.ICatalog
    {
        private static Docent.Core.CatalogObject Table(string name, string column) =>
            new(new("public", name), Docent.Core.ObjectKind.Table, [column], [new("public", name)]);
        public IReadOnlyList<Docent.Core.CatalogObject> All { get; } = [Table("t", "a"), Table("T", "b")];
        public Docent.Core.CatalogObject? Find(Docent.Core.TableName name) => All.FirstOrDefault(o => o.Name.Equals(name));
    }

    [Fact]
    public void A_view_that_differs_from_its_table_only_by_case_is_still_traced()
    {
        var view = new Docent.Core.CatalogObject(new("public", "Customers"), Docent.Core.ObjectKind.View,
            ["pan_no", "phone", "notes", "other"], [new("public", "customers")])
        {
            Definition = "SELECT name AS pan_no, city AS phone, name AS notes, pan_no AS other FROM public.customers",
        };
        // The fake catalog is keyed ignoring case, so both objects are listed here.
        var catalog = new Listed([.. new FakeCatalog().All, view]);

        var d = Erp.Check("SELECT other FROM public.\"Customers\"", catalog: catalog);

        Assert.True(!d.Allowed || d.Masked.Count == 1, "masked value returned in clear");
    }

    private sealed class Listed(IReadOnlyList<Docent.Core.CatalogObject> all) : Docent.Core.ICatalog
    {
        public IReadOnlyList<Docent.Core.CatalogObject> All => all;
        public Docent.Core.CatalogObject? Find(Docent.Core.TableName name) => all.FirstOrDefault(o => o.Name.Equals(name));
    }

    [Theory]
    [InlineData("SELECT int4 FROM (SELECT 1::text::int4) s")]
    [InlineData("SELECT \"text\" FROM (SELECT (CASE WHEN true THEN 1 END)::text) s")]
    [InlineData("SELECT name FROM (SELECT (CASE WHEN true THEN 'x' ELSE name END)::text FROM public.customers) s")]
    [InlineData("SELECT current_date FROM (SELECT CURRENT_DATE) s")]
    [InlineData("SELECT lower, coalesce FROM (SELECT lower(name), coalesce(city, '') FROM public.customers) s")]
    public void Unaliased_columns_are_named_as_the_server_names_them(string sql) => Erp.Accepted(sql);

    [Fact]
    public void A_view_written_as_pg_get_viewdef_writes_it_is_traced()
    {
        // The deparser's habits: parenthesised joins and conditions, long type names, ANY (ARRAY[...]).
        var view = new Docent.Core.CatalogObject(new("public", "v_open"), Docent.Core.ObjectKind.View,
            ["id", "pan_no", "name", "n"], [new("public", "customers"), new("public", "orders")])
        {
            Definition = """
                 SELECT c.id,
                    c.pan_no,
                    (c.name)::character varying(40) AS name,
                    count(*) AS n
                   FROM (public.customers c
                     JOIN public.orders o ON ((o.customer_id = c.id)))
                  WHERE ((o.status = ANY (ARRAY['a'::text, 'b'::text])) AND (o.order_date > (now() - '30 days'::interval)) AND (c.city ~~ 'A%'::text))
                  GROUP BY c.id, c.pan_no, c.name;
                """,
        };

        var d = Erp.Check("SELECT * FROM public.v_open", catalog: new FakeCatalog(view));

        Assert.True(d.Allowed, d.Reason);
        Assert.Equal([1], d.Masked.Select(m => m.Ordinal));
    }

    [Fact]
    public void Existing_masker_applies_the_plan()
    {
        var d = Erp.Check("SELECT name, pan_no FROM public.customers");
        var result = new Docent.Core.QueryResult(["name", "pan_no"], [["Asha", "ABCPE1234F"]], false, 1);

        var masked = new Docent.Gate.ResultMasker().Mask(result, d.Masked, Erp.Policy);

        Assert.Equal("Asha", masked.Rows[0][0]);
        Assert.Equal("******234F", masked.Rows[0][1]);
    }
}
