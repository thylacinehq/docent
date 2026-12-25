using Docent.Core;

namespace Docent.Gate.Tests;

public class ViewTests
{
    private static readonly Policy Rules = Fixture.Policy;

    private static FakeCatalog Catalog(string columns, string body, string bases = "dbo.Employee")
    {
        var c = new FakeCatalog();
        c.Table("dbo.Employee", "EmpId,Name,Dept,Phone,Salary");
        c.Table("dbo.Customers", "Code,Name");
        c.View("dbo.v", columns, "CREATE VIEW dbo.v AS " + body, bases.Split(';'));
        return c;
    }

    private static GateDecision Check(FakeCatalog c, string sql) => new QueryGate().Check(sql, Rules, c);

    private const string Mixed =
        "SELECT e.EmpId, e.Phone AS Contact, LEFT(e.Phone, 3) AS Prefix, e.Salary * 12 AS Annual, e.Salary, "
        + "e.Name FROM dbo.Employee e WHERE e.Salary > 0 AND e.Phone IS NOT NULL";

    private static readonly FakeCatalog View = Catalog("EmpId,Contact,Prefix,Annual,Salary,Name", Mixed);

    [Theory]
    [InlineData("SELECT EmpId, Name FROM dbo.v", new int[0])]
    [InlineData("SELECT Name, Contact FROM dbo.v", new[] { 1 })]
    [InlineData("SELECT x.Contact AS c FROM dbo.v x WHERE x.Name = 'a'", new[] { 0 })]
    public void Allows_unrestricted_and_masks_copies(string sql, int[] masked)
    {
        var decision = Check(View, sql);
        Assert.True(decision.Allowed, decision.Reason);
        Assert.Equal(masked, decision.Masked.Select(m => m.Ordinal));
        Assert.All(decision.Masked, m => Assert.Equal("Phone", m.Source.Column));
    }

    [Theory]
    [InlineData("SELECT * FROM dbo.v")]
    [InlineData("SELECT Prefix FROM dbo.v")]
    [InlineData("SELECT Annual FROM dbo.v")]
    [InlineData("SELECT Salary FROM dbo.v")]
    [InlineData("SELECT EmpId FROM dbo.v WHERE Annual > 1")]
    [InlineData("SELECT EmpId FROM dbo.v WHERE Contact LIKE '9%'")]
    [InlineData("SELECT LEFT(Contact, 2) FROM dbo.v")]
    [InlineData("SELECT EmpId FROM dbo.v ORDER BY Salary")]
    public void Rejects_protected_view_columns(string sql) => Assert.False(Check(View, sql).Allowed, sql);

    [Theory]
    [InlineData("SELECT CASE WHEN Phone LIKE '9%' THEN 1 ELSE 0 END AS x FROM dbo.Employee")]
    [InlineData("SELECT MAX(Phone) AS x FROM dbo.Employee")]
    [InlineData("SELECT COUNT(*) OVER (ORDER BY Salary) AS x FROM dbo.Employee")]
    [InlineData("SELECT (SELECT TOP 1 Phone FROM dbo.Employee) AS x FROM dbo.Customers")]
    [InlineData("SELECT v.x FROM dbo.Employee e CROSS APPLY (VALUES (e.Phone)) v(x)")]
    [InlineData("SELECT s.value AS x FROM dbo.Employee e CROSS APPLY STRING_SPLIT(e.Phone, '1') s")]
    [InlineData("SELECT LEFT(d.p, 2) AS x FROM (SELECT Phone AS p FROM dbo.Employee) d")]
    [InlineData("WITH a AS (SELECT Phone AS p FROM dbo.Employee) SELECT p + '' AS x FROM a")]
    [InlineData("SELECT Name AS x FROM dbo.Customers UNION ALL SELECT STR(Salary) FROM dbo.Employee")]
    [InlineData("SELECT dbo.Scramble(Phone) AS x FROM dbo.Employee")]
    public void Anything_computed_from_a_protected_column_is_restricted(string body)
    {
        var catalog = Catalog("x", body, "dbo.Employee;dbo.Customers");
        var decision = Check(catalog, "SELECT x FROM dbo.v");
        Assert.False(decision.Allowed);
        Assert.Contains("restricted", decision.Reason);
        Assert.True(Check(catalog, "SELECT COUNT(*) FROM dbo.v").Allowed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not sql at all (")]
    [InlineData("CREATE VIEW dbo.v AS SELECT Name AS x FROM dbo.Nope")]
    [InlineData("CREATE VIEW dbo.v AS SELECT Phone.ToString() AS x FROM dbo.Employee")]
    [InlineData("CREATE VIEW dbo.v AS SELECT Name AS wrong FROM dbo.Employee")]
    [InlineData("CREATE VIEW dbo.v AS SELECT Name AS x, Phone FROM dbo.Employee")]
    [InlineData("CREATE VIEW dbo.v AS SELECT x FROM dbo.v")]
    [InlineData("CREATE VIEW dbo.v AS SELECT x FROM OPENQUERY(l, 'select 1')")]
    public void Definition_that_cannot_be_checked_keeps_the_view_closed(string? definition)
    {
        var catalog = new FakeCatalog();
        catalog.Table("dbo.Employee", "EmpId,Name,Dept,Phone,Salary");
        catalog.View("dbo.v", "x", definition, "dbo.Employee");
        Assert.False(Check(catalog, "SELECT x FROM dbo.v").Allowed);
    }

    [Fact]
    public void Nested_views_carry_the_rules_up()
    {
        var c = Catalog("Contact,Name", "SELECT Phone AS Contact, Name FROM dbo.Employee");
        c.View("dbo.w", "c2,Name", "CREATE VIEW dbo.w (c2, Name) AS SELECT * FROM dbo.v", "dbo.Employee");
        c.View("dbo.u", "n", "CREATE VIEW dbo.u AS SELECT UPPER(c2) AS n FROM w", "dbo.Employee");

        var copy = Check(c, "SELECT c2 FROM dbo.w");
        Assert.True(copy.Allowed, copy.Reason);
        Assert.Equal("Phone", Assert.Single(copy.Masked).Source.Column);
        Assert.False(Check(c, "SELECT n FROM dbo.u").Allowed);
    }
}
