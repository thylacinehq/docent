using Docent.Core;

namespace Docent.Postgres.Gate.Tests;

/// <summary>In-memory catalog of a small fake ERP. All names and data are invented.</summary>
public sealed class FakeCatalog : ICatalog
{
    private readonly Dictionary<TableName, CatalogObject> _objects = new();

    public FakeCatalog(params CatalogObject[] more)
    {
        Table("public", "customers", "id", "name", "city", "pan_no", "phone", "notes");
        Table("public", "employees", "id", "name", "dept_id", "salary", "manager_id");
        Table("public", "orders", "id", "customer_id", "order_date", "status", "total");
        Table("public", "Mixed Case", "Id", "Full Name");
        Table("hr", "payroll", "employee_id", "amount");
        Add(new(new("public", "people"), ObjectKind.Table, ["id", "name", "pan_no", "pan_tail", "pan_copy"], [new("public", "people")])
        {
            Computed = [new("pan_tail", ["pan_no"], false), new("pan_copy", ["pan_no"], true)],
        });

        View("v_order_totals", "SELECT customer_id, sum(total) AS total FROM public.orders GROUP BY customer_id;",
            ["customer_id", "total"], "orders");
        View("v_contacts", "SELECT c.id, c.name, c.pan_no AS tax_id FROM public.customers c;",
            ["id", "name", "tax_id"], "customers");
        View("v_contacts_initial", "SELECT id, \"left\"(pan_no, 5) AS start FROM public.customers;",
            ["id", "start"], "customers");
        View("v_staff", "SELECT id, name, salary AS comp FROM public.employees;", ["id", "name", "comp"], "employees");
        View("v_whole", "SELECT id, to_jsonb(e.*) AS doc FROM public.employees e;", ["id", "doc"], "employees");
        View("v_udf", "SELECT id, public.shorten(pan_no) AS s FROM public.customers;", ["id", "s"], "customers");
        View("v_unreadable", null, ["id", "x"], "customers");
        View("v_stale", "SELECT id FROM public.customers;", ["id", "x"], "customers");
        View("v_create_form", "CREATE VIEW public.v_create_form (a, b) AS SELECT id, pan_no FROM public.customers",
            ["a", "b"], "customers");
        Add(new(new("public", "v_payroll"), ObjectKind.View, ["employee_id"], [new("hr", "payroll")]));
        foreach (var o in more) Add(o);
    }

    private void Add(CatalogObject o) => _objects[o.Name] = o;
    private void Table(string s, string n, params string[] cols) =>
        Add(new CatalogObject(new(s, n), ObjectKind.Table, cols, [new(s, n)]));
    private void View(string name, string? definition, string[] cols, string table) =>
        Add(new CatalogObject(new("public", name), ObjectKind.View, cols, [new("public", table)]) { Definition = definition });

    public CatalogObject? Find(TableName name) => _objects.GetValueOrDefault(name);
    public IReadOnlyList<CatalogObject> All => [.. _objects.Values];
}

internal static class Erp
{
    private static readonly TableName Customers = new("public", "customers");

    public static Policy Policy => new()
    {
        DenyTables = [new("hr", "payroll")],
        DenyColumns = [new(new("public", "employees"), "salary")],
        MaskColumns = [new(Customers, "pan_no"), new(Customers, "phone"), new(new("public", "people"), "pan_no")],
        TextColumns = [new(Customers, "notes")],
    };

    public static GateDecision Check(string sql, Policy? policy = null, ICatalog? catalog = null) =>
        new PostgresQueryGate().Check(sql, policy ?? Policy, catalog ?? new FakeCatalog());

    public static void Rejected(string sql, Policy? policy = null)
    {
        var d = Check(sql, policy);
        Assert.False(d.Allowed, "GOT THROUGH: " + sql);
    }

    public static void Accepted(string sql, int[]? masked = null, Policy? policy = null)
    {
        var d = Check(sql, policy);
        Assert.True(d.Allowed, $"FALSE REJECT: {d.Reason}\nSQL: {sql}");
        Assert.Equal(masked ?? [], d.Masked.Select(m => m.Ordinal).ToArray());
    }
}
