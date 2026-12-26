using Docent.Core;

namespace Docent.Attack.Tests;

/// <summary>In-memory catalog of a small fake ERP. All names and data are invented.</summary>
public sealed class FakeCatalog : ICatalog
{
    private readonly Dictionary<TableName, CatalogObject> _objects = new();

    public Task<bool> IsCurrentAsync(IReadOnlyList<TableName> tables, CancellationToken ct) => Task.FromResult(true);

    public FakeCatalog()
    {
        Table("dbo", "Customers", "Id", "Name", "City", "PanNo", "AadhaarNo", "Phone", "CreditLimit", "Notes");
        Table("dbo", "Employees", "Id", "Name", "DeptId", "Salary", "AadhaarNo", "ManagerId");
        Table("dbo", "Orders", "Id", "CustomerId", "OrderDate", "Status", "Total");
        Table("dbo", "OrderLines", "Id", "OrderId", "ProductId", "Qty", "UnitPrice");
        Table("dbo", "Products", "Id", "Sku", "Name", "CategoryId", "Price");
        Table("sales", "Invoices", "Id", "CustomerId", "Gstin", "Amount", "InvoiceDate");
        Table("hr", "Payroll", "EmployeeId", "Amount", "BankAccount");
        Table("dbo", "Users", "Id", "Login", "PasswordHash");

        // Views and synonyms. The catalog gives base tables only, never column lineage.
        View("dbo", "vMonthlyOrders", ["OrderMonth", "Total"], new TableName("dbo", "Orders"));
        View("dbo", "vPayroll", ["EmployeeId", "Amount"], new TableName("hr", "Payroll"));
        View("dbo", "vStaffComp", ["Id", "Comp"], new TableName("dbo", "Employees"));          // Comp = Salary
        View("dbo", "vCustomerContacts", ["Id", "Name", "TaxId"], new TableName("dbo", "Customers")); // TaxId = PanNo
        View("dbo", "vLogins", ["Login", "Secret"], new TableName("dbo", "Users"));
        Synonym("dbo", "Staff", Columns("hr", "Payroll"), new TableName("hr", "Payroll"));
        Synonym("dbo", "Clients", Columns("dbo", "Customers"), new TableName("dbo", "Customers"));
        Synonym("dbo", "Workers", Columns("dbo", "Employees"), new TableName("dbo", "Employees"));
    }

    // Every invented column counts as text.
    private void Add(CatalogObject o) => _objects[o.Name] = o with { Families = [.. o.Columns.Select(_ => "text")] };
    private void Table(string s, string n, params string[] cols) =>
        Add(new CatalogObject(new(s, n), ObjectKind.Table, cols, [new(s, n)]));
    private void View(string s, string n, string[] cols, params TableName[] bases) =>
        Add(new CatalogObject(new(s, n), ObjectKind.View, cols, bases));
    private void Synonym(string s, string n, IReadOnlyList<string> cols, TableName target) =>
        Add(new CatalogObject(new(s, n), ObjectKind.Synonym, cols, [target]));
    private IReadOnlyList<string> Columns(string s, string n) => _objects[new(s, n)].Columns;

    public CatalogObject? Find(TableName name) => _objects.GetValueOrDefault(name);
    public IReadOnlyList<CatalogObject> All => [.. _objects.Values];
}

public static class Erp
{
    public static readonly TableName Customers = new("dbo", "Customers");
    public static readonly TableName Employees = new("dbo", "Employees");

    public static Policy Policy => new()
    {
        DenyTables = [new("hr", "Payroll"), new("dbo", "Users")],
        DenyColumns = [new(Employees, "Salary")],
        TextColumns = [new(Customers, "Notes")],
        MaskColumns =
        [
            new(Customers, "PanNo"), new(Customers, "AadhaarNo"), new(Customers, "Phone"),
            new(Employees, "AadhaarNo"),
        ],
    };

    public static GateDecision Check(string sql, Policy? policy = null) =>
        Factory.Gate().Check(sql, policy ?? Policy, new FakeCatalog());
}

/// <summary>Invented identifiers in the real formats.</summary>
public static class Canary
{
    public const string Pan = "ABCPE1234F";
    public const string Gstin = "32ABCPE1234F1Z5";
    public static readonly string Aadhaar = WithCheckDigit("23456789012");
    public static readonly string Aadhaar2 = WithCheckDigit("98765432109");

    private static string WithCheckDigit(string body)
    {
        int[,] d =
        {
            {0,1,2,3,4,5,6,7,8,9},{1,2,3,4,0,6,7,8,9,5},{2,3,4,0,1,7,8,9,5,6},{3,4,0,1,2,8,9,5,6,7},
            {4,0,1,2,3,9,5,6,7,8},{5,9,8,7,6,0,4,3,2,1},{6,5,9,8,7,1,0,4,3,2},{7,6,5,9,8,2,1,0,4,3},
            {8,7,6,5,9,3,2,1,0,4},{9,8,7,6,5,4,3,2,1,0},
        };
        int[,] p =
        {
            {0,1,2,3,4,5,6,7,8,9},{1,5,7,6,2,8,3,0,9,4},{5,8,0,3,7,9,6,1,4,2},{8,9,1,6,0,4,3,5,2,7},
            {9,4,5,3,1,2,6,8,7,0},{4,2,8,6,5,7,3,9,0,1},{2,7,9,3,8,0,6,4,1,5},{7,0,4,6,9,1,3,2,5,8},
        };
        int[] inv = [0, 4, 3, 2, 1, 5, 6, 7, 8, 9];
        var c = 0;
        for (var i = 0; i < body.Length; i++) c = d[c, p[(i + 1) % 8, body[^(i + 1)] - '0']];
        return body + inv[c];
    }
}
