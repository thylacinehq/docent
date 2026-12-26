using Docent.Core;

namespace Docent.Gate.Tests;

internal sealed class FakeCatalog : ICatalog
{
    private readonly Dictionary<TableName, CatalogObject> _objects = [];
    public IReadOnlyList<CatalogObject> All => _objects.Values.ToList();
    public CatalogObject? Find(TableName name) => _objects.GetValueOrDefault(name);

    public void Set(string name, Func<CatalogObject, CatalogObject> change) =>
        _objects[Parse(name)] = change(_objects[Parse(name)]);

    public void Table(string name, string columns) => Add(name, ObjectKind.Table, columns, name);

    public void View(string name, string columns, string? definition, params string[] bases)
    {
        Add(name, ObjectKind.View, columns, bases);
        _objects[Parse(name)] = _objects[Parse(name)] with { Definition = definition };
    }

    public void Add(string name, ObjectKind kind, string columns, params string[] bases) =>
        _objects[Parse(name)] = new CatalogObject(
            Parse(name), kind, columns.Split(','), bases.Select(Parse).ToList())
        {
            Families = [.. columns.Split(',').Select(_ => "text")],
        };

    public static TableName Parse(string name)
    {
        var dot = name.IndexOf('.');
        return new TableName(name[..dot], name[(dot + 1)..]);
    }
}

internal static class Fixture
{
    public static readonly FakeCatalog Catalog = Build();

    private static FakeCatalog Build()
    {
        var c = new FakeCatalog();
        c.Table("dbo.TBL_SI_HDR", "DocNo,Branch,DocDate,CustCode,NetAmt,Status");
        c.Table("dbo.TBL_SI_DTL", "DocNo,Branch,LineNo,ItemCode,Qty,Amt");
        c.Table("dbo.TBL_RCPT_ALLOC", "DocNo,PaidAmt");
        c.Table("dbo.StockLedger", "ItemCode,Qty");
        c.Table("dbo.Customers", "Code,Name");
        c.Table("dbo.Suppliers", "Code");
        c.Table("dbo.Blocked", "Code");
        c.Table("dbo.Items", "ItemCode,Qty,ReorderLvl,Uom");
        c.Table("dbo.Customer Master", "Cust Name,GST No");
        c.Table("dbo.Accounts", "Id,ParentId");
        c.Table("dbo.Payroll", "EmpId,Name,Salary");
        c.Table("dbo.Users", "Name,PwdHash");
        c.Table("dbo.Employee", "EmpId,Name,Dept,Phone,Salary");
        c.Table("dbo.Vendor", "Id,Name,PanNo");
        c.Table("hr.Grade", "Id,Title");
        c.Table("dbo.Dup", "Id");
        c.Table("hr.Dup", "Id");
        c.Add("dbo.vw_Sales", ObjectKind.View, "DocNo,Total", "dbo.TBL_SI_HDR");
        c.Add("dbo.vw_Pay", ObjectKind.View, "Who,Amount", "dbo.Payroll");
        c.Add("dbo.vw_Staff", ObjectKind.View, "Who,Contact", "dbo.Employee");
        c.Add("dbo.syn_Pay", ObjectKind.Synonym, "EmpId,Name,Salary", "dbo.Payroll");
        c.Add("dbo.syn_Emp", ObjectKind.Synonym, "EmpId,Name,Dept,Phone,Salary", "dbo.Employee");
        c.Add("dbo.vw_Broken", ObjectKind.View, "A");
        return c;
    }

    /// <summary>Payroll and Users denied; Employee.Salary denied; Employee.Phone and Vendor.PanNo masked.</summary>
    public static readonly Policy Policy = new()
    {
        DenyTables = [new("dbo", "Payroll"), new("dbo", "Users")],
        DenyColumns = [new(new("dbo", "Employee"), "Salary")],
        MaskColumns = [new(new("dbo", "Employee"), "Phone"), new(new("dbo", "Vendor"), "PanNo")],
    };

    public static GateDecision Check(string sql, Policy? policy = null) =>
        new QueryGate().Check(sql, policy ?? Policy, Catalog);
}
