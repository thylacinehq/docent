using Docent.Core;

namespace Docent.Gate.Tests;

public class GroupByMaskedTests
{
    private static readonly Policy On = Fixture.Policy with { AllowGroupByMasked = true };

    [Theory]
    [InlineData("SELECT Phone, COUNT(*) FROM dbo.Employee GROUP BY Phone", 0)]
    [InlineData("SELECT Dept, e.Phone AS p, COUNT(*) c FROM dbo.Employee e GROUP BY Dept, e.Phone HAVING COUNT(*) > 1 ORDER BY c DESC", 1)]
    [InlineData("SELECT x.p, COUNT(*) FROM (SELECT Phone AS p FROM dbo.Employee) x GROUP BY x.p", 0)]
    public void Allows_grouping_on_a_selected_masked_column(string sql, int ordinal)
    {
        var decision = Fixture.Check(sql, On);
        Assert.True(decision.Allowed, decision.Reason);
        Assert.Equal([ordinal], decision.Masked.Select(m => m.Ordinal));
        Assert.False(Fixture.Check(sql).Allowed);
    }

    [Theory]
    [InlineData("SELECT COUNT(*) FROM dbo.Employee GROUP BY Phone")]
    [InlineData("SELECT e.Phone FROM dbo.Employee e, dbo.Employee f GROUP BY f.Phone")]
    [InlineData("SELECT Phone FROM dbo.Employee WHERE Phone = '1' GROUP BY Phone")]
    [InlineData("SELECT Phone FROM dbo.Employee GROUP BY Phone HAVING Phone > '1'")]
    [InlineData("SELECT Phone FROM dbo.Employee GROUP BY Phone HAVING MAX(Phone) > '1'")]
    [InlineData("SELECT Phone FROM dbo.Employee GROUP BY Phone ORDER BY Phone")]
    [InlineData("SELECT Phone FROM dbo.Employee e JOIN dbo.Customers c ON c.Code = e.Phone GROUP BY Phone")]
    [InlineData("SELECT LEFT(Phone, 2) FROM dbo.Employee GROUP BY Phone")]
    [InlineData("SELECT Phone FROM dbo.Employee GROUP BY LEFT(Phone, 2)")]
    [InlineData("SELECT Phone FROM dbo.Employee GROUP BY ROLLUP (Phone)")]
    [InlineData("SELECT DISTINCT Phone FROM dbo.Employee")]
    [InlineData("SELECT Name FROM dbo.Employee WHERE EXISTS (SELECT Phone FROM dbo.Employee GROUP BY Phone HAVING COUNT(*) > 1)")]
    // a typed-in guess must never share a label space with a masked column
    [InlineData("SELECT p, COUNT(*) FROM (SELECT Phone AS p FROM dbo.Employee UNION ALL SELECT '9876543210') x GROUP BY p")]
    [InlineData("SELECT Phone FROM dbo.Employee UNION ALL SELECT '9876543210'")]
    public void Still_rejects_other_uses(string sql) => Assert.False(Fixture.Check(sql, On).Allowed, sql);

    [Fact]
    public void Labels_are_stable_per_value_and_hide_it()
    {
        var source = new ColumnName(new("dbo", "Employee"), "Phone");
        var result = new QueryResult(["p"], [["9876543210"], ["9876543211"], ["9876543210"], [null]], false, 1);
        var rows = new ResultMasker().Mask(result, [new(0, source)], On).Rows;

        Assert.Equal(rows[0][0], rows[2][0]);
        Assert.NotEqual(rows[0][0], rows[1][0]);
        Assert.Null(rows[3][0]);
        Assert.Matches("^masked-[a-z]{20}$", (string)rows[0][0]!);

        var other = new ResultMasker().Mask(result, [new(0, new(new("dbo", "Vendor"), "PanNo"))], On).Rows;
        Assert.NotEqual(rows[0][0], other[0][0]);
    }
}
