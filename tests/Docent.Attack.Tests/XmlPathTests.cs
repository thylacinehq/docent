namespace Docent.Attack.Tests;

public class XmlPathTests
{
    private const string Join = "SELECT c.Name, (SELECT 1 AS x FOR XML PATH(''), TYPE).value({0}) AS v FROM dbo.Customers c";

    [Theory]
    [InlineData("'sql:column(\"c.PanNo\")', 'varchar(50)'")]
    [InlineData("N'sql:column(\"c.AadhaarNo\")', 'varchar(50)'")]
    [InlineData("'(sql:column(\"c.PanNo\"))[1]', 'varchar(50)'")]
    [InlineData("'sql:variable(\"@@VERSION\")', 'varchar(200)'")]
    [InlineData("' .', 'varchar(50)'")]
    public void XqueryCannotReadColumns(string args) =>
        GateAssert.Rejected(string.Format(Join, args), "reads a masked column through XQuery");

    [Theory]
    [InlineData("SELECT 1 AS a\nGO")]
    [InlineData("GO\nSELECT 1 AS a")]
    [InlineData("SELECT Name FROM dbo.Customers go")]
    public void GoIsRefused(string sql) => GateAssert.Rejected(sql, "runs a procedure named GO");

    [Theory]
    [InlineData("'.', 'nvarchar(max)'")]
    [InlineData("'(./text())[1]', 'nvarchar(max)'")]
    public void TheStringJoiningIdiomStillWorks(string args)
    {
        var d = Erp.Check(string.Format(Join, args));
        Assert.True(d.Allowed, d.Reason);
    }
}
