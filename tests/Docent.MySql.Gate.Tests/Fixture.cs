using Docent.Core;

namespace Docent.MySql.Gate.Tests;

/// <summary>A small invented ERP. View bodies are written the way the servers store them.</summary>
public sealed class FakeCatalog : ICatalog
{
    private readonly Dictionary<TableName, CatalogObject> _objects = new();

    public static readonly Dictionary<string, (string[] Columns, TableName[] Bases, string Definition)> Views = new()
    {
        ["v_orders"] = (["id", "total"], [new("erp", "orders")],
            "select `erp`.`orders`.`id` AS `id`,`erp`.`orders`.`total` AS `total` from `erp`.`orders`"),
        ["v_contacts"] = (["id", "tax"], [new("erp", "customers")],
            "select `erp`.`customers`.`id` AS `id`,`erp`.`customers`.`pan` AS `tax` from `erp`.`customers`"),
        ["v_comp"] = (["id", "comp"], [new("erp", "employees")],
            "select `erp`.`employees`.`id` AS `id`,(`erp`.`employees`.`salary` + 0) AS `comp` from `erp`.`employees`"),
        ["v_payroll"] = (["emp_id", "amount"], [new("hr", "payroll")],
            "select `hr`.`payroll`.`emp_id` AS `emp_id`,`hr`.`payroll`.`amount` AS `amount` from `hr`.`payroll`"),
    };

    public FakeCatalog()
    {
        Table("erp", "customers", "id", "name", "city", "pan", "aadhaar", "phone", "notes");
        Table("erp", "employees", "id", "name", "dept", "salary");
        Table("erp", "orders", "id", "customer_id", "total", "status", "placed");
        Table("erp", "users", "id", "login", "password_hash");
        Table("hr", "payroll", "emp_id", "amount");
        foreach (var (name, view) in Views) View("erp", name, view.Columns, view.Definition, view.Bases);

        // The column types of LiveTests, as MySqlCatalog gives them.
        Typed("customers", "int", "text", "text", "text", "text", "text", "text");
        Typed("employees", "int", "text", "int", "int");
        Typed("orders", "int", "int", "decimal(10,2)", "text", "date");
        Typed("users", "int", "text", "text");
        Typed("v_orders", "int", "decimal(10,2)");
        Typed("v_contacts", "int", "text");
    }

    private void Typed(string name, params string[] families) =>
        Set(new("erp", name), o => o with { Families = families });

    public void Set(TableName name, Func<CatalogObject, CatalogObject> change) => _objects[name] = change(_objects[name]);

    public void Add(CatalogObject o) => _objects[o.Name] = o;

    private void Table(string schema, string name, params string[] columns) =>
        Add(new CatalogObject(new(schema, name), ObjectKind.Table, columns, [new(schema, name)]));

    public void View(string schema, string name, string[] columns, string? definition, params TableName[] bases) =>
        Add(new CatalogObject(new(schema, name), ObjectKind.View, columns, bases) { Definition = definition });

    public CatalogObject? Find(TableName name) => _objects.GetValueOrDefault(name);
    public IReadOnlyList<CatalogObject> All => [.. _objects.Values];
}

internal static class Erp
{
    public static readonly TableName Customers = new("erp", "customers");
    public static readonly TableName Employees = new("erp", "employees");

    public static Policy Policy => new()
    {
        DenyTables = [new("hr", "payroll"), new("erp", "users")],
        DenyColumns = [new(Employees, "salary")],
        MaskColumns = [new(Customers, "pan"), new(Customers, "aadhaar"), new(Customers, "phone")],
        TextColumns = [new(Customers, "notes")],
    };

    public static GateDecision Check(string sql, Policy? policy = null, ICatalog? catalog = null) =>
        new MySqlQueryGate("erp").Check(sql, policy ?? Policy, catalog ?? new FakeCatalog());
}
