using Docent.Core;

namespace Docent.Gate.Tests;

/// <summary>Cases where SQL Server 2022 was seen to bind a name, or count columns, unlike the obvious reading.</summary>
public class BindingTests
{
    private static void Rejected(string sql, Policy? policy = null)
    {
        var decision = Fixture.Check(sql, policy);
        Assert.False(decision.Allowed, sql);
    }

    private static int[] Masked(string sql)
    {
        var decision = Fixture.Check(sql);
        Assert.True(decision.Allowed, decision.Reason);
        return decision.Masked.Select(m => m.Ordinal).ToArray();
    }

    // A width-insensitive collation reads a full-width name as the plain one, so the inner table wins.
    [Theory]
    [InlineData("SELECT x.a FROM (SELECT Name AS [Ｓalary] FROM dbo.Customers) o CROSS APPLY (SELECT Ｓalary AS a FROM dbo.Employee) x")]
    [InlineData("SELECT (SELECT TOP 1 Ｐhone FROM dbo.Employee) AS a FROM (SELECT Name AS [Ｐhone] FROM dbo.Customers) o")]
    [InlineData("SELECT o.Code FROM (SELECT Code, Name AS [Ｓalary] FROM dbo.Customers) o WHERE EXISTS (SELECT 1 FROM dbo.Employee WHERE Ｓalary > 1)")]
    public void A_look_alike_name_cannot_bind_to_an_outer_column(string sql) => Rejected(sql);

    // On a case-sensitive server the inner column does not match, so the name binds further out.
    [Theory]
    [InlineData("SELECT (SELECT TOP 1 Phone FROM (SELECT Name AS phone FROM dbo.Customers) d) AS a FROM dbo.Employee")]
    [InlineData("SELECT (SELECT TOP 1 SALARY FROM (SELECT Name AS salary FROM dbo.Customers) d) AS a FROM dbo.Employee")]
    public void A_name_differing_by_case_cannot_hide_a_protected_outer_column(string sql) => Rejected(sql);

    [Fact]
    public void An_inner_column_stored_full_width_is_not_skipped_over()
    {
        var catalog = new FakeCatalog();
        catalog.Table("dbo.Employee", "Id,Phone");
        catalog.Table("dbo.Odd", "Ｐhone");
        var sql = "SELECT (SELECT TOP 1 Phone FROM dbo.Odd) AS a FROM dbo.Employee";
        Assert.False(new QueryGate().Check(sql, Fixture.Policy, catalog).Allowed);
    }

    [Theory]
    [InlineData("SELECT d.[Amt ₹] FROM (SELECT Name AS [Amt ₹] FROM dbo.Customers) d")]
    [InlineData("SELECT [Amt ₹] FROM (SELECT Name AS [Amt ₹] FROM dbo.Customers) d")]
    [InlineData("SELECT (SELECT TOP 1 d.[Amt ₹] FROM dbo.Vendor) AS a FROM (SELECT Name AS [Amt ₹] FROM dbo.Customers) d")]
    [InlineData("SELECT (SELECT TOP 1 name FROM dbo.Vendor) AS a FROM dbo.Customers")]
    public void Ordinary_unicode_and_lower_case_names_still_work(string sql) => Masked(sql);

    // STRING_SPLIT returns the ordinal column only when the third argument is 1.
    [Theory]
    [InlineData("SELECT * FROM STRING_SPLIT('a', ',', 0) s CROSS JOIN (SELECT Phone FROM dbo.Employee) e", 1)]
    [InlineData("SELECT * FROM STRING_SPLIT('a', ',', NULL) s CROSS JOIN (SELECT Phone FROM dbo.Employee) e", 1)]
    [InlineData("SELECT * FROM STRING_SPLIT('a', ',', 1) s CROSS JOIN (SELECT Phone FROM dbo.Employee) e", 2)]
    [InlineData("SELECT * FROM STRING_SPLIT('a', ',') s CROSS JOIN (SELECT Phone FROM dbo.Employee) e", 1)]
    public void Split_has_the_columns_the_server_returns(string sql, int ordinal) =>
        Assert.Equal([ordinal], Masked(sql));

    [Theory]
    [InlineData("SELECT * FROM STRING_SPLIT('a', ',', 1 - 1) s")]
    [InlineData("SELECT * FROM STRING_SPLIT('a', ',', 2) s")]
    [InlineData("SELECT s.ordinal FROM STRING_SPLIT('a', ',', 0) s")]
    public void Split_with_an_unknown_shape_is_refused(string sql) => Rejected(sql);

    // With COLLATE the server sorts by the source column, not by the alias of the same name.
    [Theory]
    [InlineData("SELECT Name AS Phone FROM dbo.Employee ORDER BY Phone COLLATE Latin1_General_BIN")]
    [InlineData("SELECT Name AS Phone FROM dbo.Employee ORDER BY +Phone COLLATE Latin1_General_BIN")]
    [InlineData("SELECT Name AS Phone FROM dbo.Employee ORDER BY (Phone) COLLATE Latin1_General_BIN")]
    [InlineData("SELECT Name AS Salary FROM dbo.Employee ORDER BY Salary COLLATE Latin1_General_BIN")]
    // The same happens on a case-sensitive server when the alias differs by case.
    [InlineData("SELECT Name AS phone FROM dbo.Employee ORDER BY Phone")]
    [InlineData("SELECT Name AS salary FROM dbo.Employee ORDER BY Salary")]
    // The server folds a double minus into a column position.
    [InlineData("SELECT Name, Phone FROM dbo.Employee ORDER BY - -2")]
    [InlineData("SELECT Name, Phone FROM dbo.Employee ORDER BY -(-(2))")]
    [InlineData("SELECT Name, Phone FROM dbo.Employee UNION ALL SELECT Name, Name FROM dbo.Customers ORDER BY - + - 2")]
    public void Order_by_cannot_reach_a_protected_column(string sql) => Rejected(sql);

    [Theory]
    [InlineData("SELECT Dept, COUNT(*) AS Total FROM dbo.Employee GROUP BY Dept ORDER BY total DESC")]
    [InlineData("SELECT Name FROM dbo.Employee ORDER BY Name COLLATE Latin1_General_BIN")]
    [InlineData("SELECT Name AS Phone FROM dbo.Employee ORDER BY Phone")]
    [InlineData("SELECT Name AS Salary FROM dbo.Employee ORDER BY (Salary)")]
    [InlineData("SELECT Phone, Name FROM dbo.Employee ORDER BY - -2")]
    public void Ordinary_order_by_still_works(string sql) => Masked(sql);

    [Fact]
    public void A_view_cannot_hide_lineage_behind_a_case_difference()
    {
        var catalog = new FakeCatalog();
        catalog.Table("dbo.Employee", "EmpId,Name,Dept,Phone,Salary");
        catalog.Table("dbo.Customers", "Code,Name");
        catalog.View("dbo.v", "x",
            "CREATE VIEW dbo.v AS SELECT (SELECT TOP 1 Phone FROM (SELECT Name AS phone FROM dbo.Customers) d) AS x "
            + "FROM dbo.Employee",
            "dbo.Employee", "dbo.Customers");
        Assert.False(new QueryGate().Check("SELECT x FROM dbo.v", Fixture.Policy, catalog).Allowed);
    }
}
