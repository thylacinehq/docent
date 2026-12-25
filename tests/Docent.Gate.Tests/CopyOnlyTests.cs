using Docent.Core;

namespace Docent.Gate.Tests;

public class CopyOnlyTests
{
    /// <summary>Employee.Phone is masked and Employee.Dept is declared free text.</summary>
    private static readonly Policy Rules = Fixture.Policy with
    {
        TextColumns = [new(new("dbo", "Employee"), "Dept")],
    };

    private static FakeCatalog Catalog(string columns = "x", string? body = null)
    {
        var c = new FakeCatalog();
        c.Table("dbo.Employee", "EmpId,Name,Dept,Phone,Salary");
        c.Table("dbo.Vendor", "Id,Name,PanNo");
        if (body is not null) c.View("dbo.v", columns, "CREATE VIEW dbo.v AS " + body, "dbo.Employee");
        return c;
    }

    private static GateDecision Check(string sql, Policy? policy = null, FakeCatalog? catalog = null) =>
        new QueryGate().Check(sql, policy ?? Rules, catalog ?? Catalog());

    [Theory]
    [InlineData("SELECT Name FROM dbo.Employee WHERE Phone IS NULL")]
    [InlineData("SELECT Name FROM dbo.Employee WHERE Phone IS NOT NULL")]
    [InlineData("SELECT Name FROM dbo.Employee e WHERE NOT (e.Phone IS NULL)")]
    [InlineData("SELECT CASE WHEN Phone IS NULL THEN 0 ELSE 1 END FROM dbo.Employee")]
    [InlineData("WITH a AS (SELECT Name, Phone AS p FROM dbo.Employee) SELECT Name FROM a WHERE p IS NULL")]
    public void Masked_column_may_be_tested_for_null(string sql)
    {
        var decision = Check(sql);
        Assert.True(decision.Allowed, decision.Reason);
    }

    [Theory]
    [InlineData("SELECT Name FROM dbo.Employee WHERE NULLIF(Phone, 'x') IS NULL")]
    [InlineData("SELECT Name FROM dbo.Employee WHERE (Phone) IS NULL")]
    [InlineData("SELECT Name FROM dbo.Employee WHERE Phone COLLATE Latin1_General_BIN IS NULL")]
    [InlineData("SELECT Name FROM dbo.Employee WHERE Phone + '' IS NOT NULL")]
    [InlineData("SELECT Name FROM dbo.Employee WHERE (SELECT TOP 1 Phone FROM dbo.Employee) IS NULL")]
    public void Nothing_around_the_column_is_allowed(string sql) => Assert.False(Check(sql).Allowed, sql);

    [Theory]
    [InlineData("SELECT Dept FROM dbo.Employee")]
    [InlineData("SELECT * FROM (SELECT Name, Dept FROM dbo.Employee) d")]
    [InlineData("WITH a AS (SELECT Dept AS d FROM dbo.Employee) SELECT d AS e FROM a")]
    [InlineData("SELECT Name FROM dbo.Employee UNION ALL SELECT Dept FROM dbo.Employee")]
    public void Text_column_may_be_copied(string sql)
    {
        var decision = Check(sql);
        Assert.True(decision.Allowed, decision.Reason);
        Assert.Empty(decision.Masked);
    }

    [Theory]
    [InlineData("SELECT LEFT(Dept, 2) FROM dbo.Employee")]
    [InlineData("SELECT Dept + '' FROM dbo.Employee")]
    [InlineData("SELECT COUNT(Dept) FROM dbo.Employee")]
    [InlineData("SELECT Name FROM dbo.Employee WHERE Dept = 'a'")]
    [InlineData("SELECT Name FROM dbo.Employee WHERE Dept IS NULL")]
    [InlineData("SELECT Dept FROM dbo.Employee GROUP BY Dept")]
    [InlineData("SELECT DISTINCT Dept FROM dbo.Employee")]
    [InlineData("SELECT Dept FROM dbo.Employee ORDER BY Dept")]
    [InlineData("SELECT Dept AS d FROM dbo.Employee ORDER BY d")]
    [InlineData("SELECT Name, Dept FROM dbo.Employee ORDER BY 2")]
    [InlineData("SELECT LEFT(d, 2) FROM (SELECT * FROM (SELECT Dept AS d FROM dbo.Employee) a) b")]
    [InlineData("WITH a AS (SELECT Dept AS d FROM dbo.Employee) SELECT Name FROM dbo.Employee, a WHERE d = 'a'")]
    [InlineData("SELECT Dept FROM dbo.Employee UNION SELECT Name FROM dbo.Employee")]
    [InlineData("SELECT (SELECT TOP 1 Dept FROM dbo.Employee)")]
    [InlineData("SELECT Dept FROM dbo.Employee FOR XML PATH")]
    [InlineData("SELECT s.value FROM dbo.Employee e CROSS APPLY STRING_SPLIT(e.Dept, ' ') s")]
    [InlineData("SELECT v.y FROM dbo.Employee e CROSS APPLY (VALUES (LEFT(e.Dept, 1))) v(y)")]
    public void Text_column_cannot_be_used(string sql)
    {
        var decision = Check(sql);
        Assert.False(decision.Allowed, sql);
        Assert.NotEqual("the query could not be checked", decision.Reason);
    }

    [Theory]
    [InlineData("SELECT Dept FROM dbo.Employee GROUP BY Dept")]
    [InlineData("SELECT x FROM (SELECT Dept AS x FROM dbo.Employee UNION ALL SELECT Phone FROM dbo.Employee) d GROUP BY x")]
    public void Group_by_switch_does_not_open_text_columns(string sql) =>
        Assert.False(Check(sql, Rules with { AllowGroupByMasked = true }).Allowed, sql);

    [Theory]
    [InlineData("SELECT Dept FROM dbo.Employee UNION ALL SELECT Phone FROM dbo.Employee")]
    [InlineData("SELECT Phone FROM dbo.Employee UNION ALL SELECT Dept FROM dbo.Employee")]
    public void Masked_outranks_text_in_a_union(string sql)
    {
        var decision = Check(sql);
        Assert.True(decision.Allowed, decision.Reason);
        Assert.Equal("Phone", Assert.Single(decision.Masked).Source.Column);
        Assert.False(Check($"SELECT COUNT(*) FROM ({sql}) d(x) WHERE x IS NULL").Allowed);
    }

    [Fact]
    public void Views_carry_the_text_rule()
    {
        var copy = Catalog("x", "SELECT Dept AS x FROM dbo.Employee");
        Assert.True(Check("SELECT x FROM dbo.v", catalog: copy).Allowed);
        Assert.False(Check("SELECT UPPER(x) FROM dbo.v", catalog: copy).Allowed);
        Assert.False(Check("SELECT x FROM dbo.v ORDER BY x", catalog: copy).Allowed);

        var computed = Catalog("x", "SELECT LEFT(Dept, 1) AS x FROM dbo.Employee");
        Assert.False(Check("SELECT x FROM dbo.v", catalog: computed).Allowed);
    }

    [Theory]
    [InlineData("SELECT 1; SELECT 2")]
    [InlineData("DECLARE @x int; SELECT @x")]
    [InlineData("DECLARE @x int")]
    [InlineData("SELECT Name FROM dbo.Employee WHERE EmpId = @x")]
    [InlineData("SELECT Name INTO #t FROM dbo.Employee")]
    [InlineData("SELECT * FROM #t")]
    [InlineData("CREATE TABLE #t (a int)")]
    public void Rejection_says_how_to_rewrite(string sql)
    {
        var decision = Check(sql);
        Assert.False(decision.Allowed);
        Assert.Contains("common table expression", decision.Reason);
    }

    [Fact]
    public void A_thousand_cross_joins_are_rejected_quickly()
    {
        var sql = "SELECT 1 FROM dbo.Vendor a" + string.Concat(Enumerable.Range(0, 1000).Select(i => $",dbo.Vendor a{i}"));
        var joins = "SELECT 1 FROM dbo.Vendor a"
            + string.Concat(Enumerable.Range(0, 1000).Select(i => $" CROSS JOIN dbo.Vendor a{i}"));
        foreach (var query in new[] { sql, joins })
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var decision = Check(query);
            Assert.False(decision.Allowed);
            Assert.Contains("table references", decision.Reason);
            Assert.True(timer.Elapsed < TimeSpan.FromSeconds(2), timer.Elapsed.ToString());
        }
    }
}
