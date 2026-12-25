using Docent.Core;

namespace Docent.Gate.Tests;

public class RejectTests
{
    private static void Rejected(string sql, Policy? policy = null)
    {
        var decision = Fixture.Check(sql, policy);
        Assert.False(decision.Allowed, "allowed: " + sql);
        Assert.NotEqual("the query could not be checked", decision.Reason);
        Assert.Empty(decision.Masked);
    }

    [Theory]
    // statements
    [InlineData("")]
    [InlineData("-- nothing")]
    [InlineData("DROP TABLE dbo.Customers")]
    [InlineData("SELECT 1; SELECT 2")]
    [InlineData("SELECT 1 SELECT 2")]
    [InlineData("SELECT 1; DELETE FROM dbo.Customers")]
    [InlineData("SELECT 1\nGO\nSELECT 2")]
    [InlineData("SELECT * INTO dbo.zz_copy FROM dbo.Customers")]
    [InlineData("SELECT * INTO #t FROM dbo.Customers")]
    [InlineData("EXEC sp_who")]
    [InlineData("sp_who")]
    [InlineData("WAITFOR DELAY '00:00:30'")]
    [InlineData("UPDATE dbo.Customers SET Name = 'x'")]
    [InlineData("WITH a AS (SELECT Code FROM dbo.Customers) DELETE FROM a")]
    [InlineData("DECLARE @x int; SELECT @x")]
    [InlineData("SELECT @x = Code FROM dbo.Customers")]
    [InlineData("SELECT * FROM dbo.Customers WHERE Code = @x")]
    [InlineData("SELEC * FROM dbo.Customers")]
    [InlineData("SELECT 1 /* open")]
    // remote and file access
    [InlineData("SELECT * FROM OPENROWSET('SQLNCLI','Server=x;Trusted_Connection=yes','SELECT 1')")]
    [InlineData("SELECT * FROM OPENROWSET(BULK 'C:\\x.txt', SINGLE_CLOB) AS f")]
    [InlineData("SELECT * FROM OPENQUERY(LINKED1, 'SELECT * FROM t')")]
    [InlineData("SELECT * FROM OPENDATASOURCE('SQLNCLI','Data Source=x').db.dbo.t")]
    [InlineData("SELECT * FROM LINKED1.erp.dbo.Customers")]
    [InlineData("SELECT * FROM otherdb.dbo.Customers")]
    [InlineData("SELECT * FROM otherdb..Customers")]
    [InlineData("SELECT otherdb.dbo.Customers.Name FROM dbo.Customers")]
    [InlineData("SELECT * FROM OPENJSON('[1]')")]
    // system objects and state
    [InlineData("SELECT * FROM sys.objects")]
    [InlineData("SELECT * FROM INFORMATION_SCHEMA.TABLES")]
    [InlineData("SELECT * FROM sysobjects")]
    [InlineData("SELECT * FROM dbo.syscolumns")]
    [InlineData("SELECT * FROM #temp")]
    [InlineData("SELECT @@VERSION")]
    [InlineData("SELECT SUSER_SNAME()")]
    [InlineData("SELECT SYSTEM_USER")]
    [InlineData("SELECT SESSION_USER")]
    [InlineData("SELECT DB_NAME()")]
    [InlineData("SELECT OBJECT_DEFINITION(1)")]
    [InlineData("SELECT SERVERPROPERTY('MachineName')")]
    [InlineData("SELECT OBJECT_ID('dbo.Payroll')")]
    [InlineData("SELECT dbo.fn_GetSalary(1)")]
    [InlineData("SELECT * FROM dbo.fn_AllPay()")]
    [InlineData("SELECT * FROM fn_my_permissions(NULL, 'SERVER')")]
    [InlineData("SELECT NEXT VALUE FOR dbo.Seq")]
    [InlineData("SELECT {fn DATABASE()}")]
    [InlineData("SELECT Name.ToString() FROM dbo.Customers")]
    [InlineData("SELECT CAST(Name AS dbo.MyType) FROM dbo.Customers")]
    // hints and clauses
    [InlineData("SELECT * FROM dbo.Customers WITH (NOLOCK)")]
    [InlineData("SELECT * FROM dbo.Customers (NOLOCK)")]
    [InlineData("SELECT * FROM dbo.Customers WITH (READUNCOMMITTED)")]
    [InlineData("SELECT * FROM dbo.Customers WITH (UPDLOCK, HOLDLOCK)")]
    [InlineData("SELECT * FROM dbo.Customers WITH (TABLOCKX)")]
    [InlineData("SELECT * FROM dbo.Customers FOR XML AUTO")]
    [InlineData("SELECT * FROM dbo.Customers FOR JSON PATH")]
    [InlineData("SELECT (SELECT * FROM dbo.Customers FOR JSON PATH)")]
    [InlineData("SELECT * FROM dbo.Customers FOR BROWSE")]
    [InlineData("SELECT * FROM dbo.Customers OPTION (USE HINT('x'))")]
    [InlineData("SELECT * FROM dbo.Customers TABLESAMPLE (10 ROWS)")]
    // unknown or unresolved
    [InlineData("SELECT * FROM dbo.Nope")]
    [InlineData("SELECT Nope FROM dbo.Customers")]
    [InlineData("SELECT * FROM Grade")]
    [InlineData("SELECT * FROM Dup")]
    [InlineData("SELECT * FROM dbo.vw_Broken")]
    [InlineData("SELECT x.Name FROM dbo.Customers c")]
    [InlineData("SELECT Code FROM dbo.Customers c, dbo.Suppliers s")]
    [InlineData("SELECT * FROM dbo.Customers a, dbo.Suppliers a")]
    // denied tables anywhere
    [InlineData("SELECT * FROM dbo.Payroll")]
    [InlineData("SELECT * FROM [dbo].[payroll]")]
    [InlineData("SELECT * FROM Payroll")]
    [InlineData("SELECT * FROM dbo.[Payroll ]")]
    [InlineData("SELECT * FROM dbo.Ｐayroll")]
    [InlineData("WITH x AS (SELECT * FROM dbo.Payroll) SELECT * FROM x")]
    [InlineData("WITH x AS (SELECT * FROM dbo.Payroll) SELECT 1")]
    [InlineData("SELECT Code FROM dbo.Customers WHERE 1=0 UNION SELECT Name FROM dbo.Users")]
    [InlineData("SELECT * FROM dbo.Customers WHERE Code = (SELECT TOP 1 Name FROM dbo.Payroll)")]
    [InlineData("SELECT * FROM dbo.Customers c WHERE EXISTS (SELECT 1 FROM [dbo].[payroll] p)")]
    [InlineData("SELECT * FROM (SELECT Name FROM dbo.Payroll) d")]
    [InlineData("SELECT * FROM dbo.Customers ORDER BY (SELECT MAX(Salary) FROM dbo.Payroll)")]
    [InlineData("SELECT TOP ((SELECT COUNT(*) FROM dbo.Payroll)) * FROM dbo.Customers")]
    [InlineData("SELECT * FROM dbo.vw_Pay")]
    [InlineData("SELECT * FROM dbo.syn_Pay")]
    // CTE names and shadowing
    [InlineData("WITH Payroll AS (SELECT * FROM dbo.Payroll) SELECT * FROM Payroll")]
    [InlineData("WITH Payroll AS (SELECT * FROM Payroll) SELECT * FROM Payroll")]
    [InlineData("WITH a AS (SELECT * FROM Payroll), Payroll AS (SELECT 1 AS n) SELECT * FROM a")]
    [InlineData("WITH Payroll AS (SELECT 1 AS n) SELECT * FROM dbo.Payroll")]
    [InlineData("WITH Payroll AS (SELECT 1 AS n) SELECT * FROM payroll")]
    public void Rejects(string sql) => Rejected(sql);

    [Theory]
    // denied column, anywhere
    [InlineData("SELECT Salary FROM dbo.Employee")]
    [InlineData("SELECT [salary] FROM dbo.Employee")]
    [InlineData("SELECT dbo.Employee.Salary FROM dbo.Employee")]
    [InlineData("SELECT * FROM dbo.Employee")]
    [InlineData("SELECT e.* FROM dbo.Employee e")]
    [InlineData("SELECT EmpId FROM (SELECT * FROM dbo.Employee) x")]
    [InlineData("WITH a AS (SELECT * FROM dbo.Employee) SELECT EmpId FROM a")]
    [InlineData("SELECT EmpId FROM dbo.Employee WHERE Salary > 10")]
    [InlineData("SELECT EmpId FROM dbo.Employee ORDER BY Salary")]
    [InlineData("SELECT Dept, SUM(Salary) FROM dbo.Employee GROUP BY Dept")]
    [InlineData("SELECT CHECKSUM(*) FROM dbo.Employee")]
    [InlineData("SELECT * FROM dbo.syn_Emp")]
    [InlineData("SELECT Who FROM dbo.vw_Staff")]
    [InlineData("SELECT (SELECT * FROM dbo.Employee FOR XML PATH(''))")]
    [InlineData("SELECT * FROM dbo.Employee PIVOT (COUNT(EmpId) FOR Dept IN ([a])) p")]
    [InlineData("SELECT c.Name FROM dbo.Customers c WHERE EXISTS (SELECT 1 FROM dbo.Employee WHERE Salary > 1)")]
    // masked column used for anything but a plain copy
    [InlineData("SELECT LEFT(Phone, 5) FROM dbo.Employee")]
    [InlineData("SELECT Phone + '' FROM dbo.Employee")]
    [InlineData("SELECT (Phone) FROM dbo.Employee")]
    [InlineData("SELECT Phone COLLATE Latin1_General_BIN FROM dbo.Employee")]
    [InlineData("SELECT CONCAT(Name, Phone) FROM dbo.Employee")]
    [InlineData("SELECT MIN(Phone) FROM dbo.Employee")]
    [InlineData("SELECT COUNT(DISTINCT Phone) FROM dbo.Employee")]
    [InlineData("SELECT CAST(Phone AS bigint) FROM dbo.Employee")]
    [InlineData("SELECT CASE WHEN Phone LIKE '9%' THEN 1 ELSE 0 END FROM dbo.Employee")]
    [InlineData("SELECT Name FROM dbo.Employee WHERE Phone LIKE '98%'")]
    [InlineData("SELECT Name FROM dbo.Employee WHERE NULLIF(Phone, 'x') IS NULL")]
    [InlineData("SELECT Phone FROM dbo.Employee ORDER BY Phone")]
    [InlineData("SELECT Phone AS p FROM dbo.Employee ORDER BY p")]
    [InlineData("SELECT Name, Phone FROM dbo.Employee ORDER BY 2")]
    [InlineData("SELECT DISTINCT Phone FROM dbo.Employee")]
    [InlineData("SELECT Phone FROM dbo.Employee GROUP BY Phone")]
    [InlineData("SELECT e.Name FROM dbo.Employee e JOIN dbo.Customers c ON c.Code = e.Phone")]
    [InlineData("SELECT Name FROM dbo.Customers WHERE Code IN (SELECT Phone FROM dbo.Employee)")]
    [InlineData("SELECT Name FROM dbo.Customers WHERE Code = ANY (SELECT Phone FROM dbo.Employee)")]
    [InlineData("SELECT (SELECT TOP 1 Phone FROM dbo.Employee)")]
    [InlineData("SELECT Phone FROM dbo.Employee UNION SELECT Code FROM dbo.Customers")]
    [InlineData("SELECT Code FROM dbo.Customers INTERSECT SELECT Phone FROM dbo.Employee")]
    [InlineData("SELECT Code FROM dbo.Customers EXCEPT SELECT Phone FROM dbo.Employee")]
    [InlineData("SELECT LEFT(p, 3) FROM (SELECT Phone AS p FROM dbo.Employee) x")]
    [InlineData("WITH a AS (SELECT Phone AS p FROM dbo.Employee) SELECT UPPER(p) FROM a")]
    [InlineData("WITH a AS (SELECT Code AS p FROM dbo.Customers UNION ALL SELECT Phone FROM dbo.Employee) SELECT p FROM a WHERE p > '9'")]
    [InlineData("SELECT v.p FROM dbo.Employee e CROSS APPLY (VALUES (e.Phone)) v(p)")]
    [InlineData("SELECT x.n FROM dbo.Employee e CROSS APPLY (SELECT LEN(e.Phone) AS n) x")]
    [InlineData("SELECT s.value FROM dbo.Employee e CROSS APPLY STRING_SPLIT(e.Phone, '1') s")]
    [InlineData("WITH r AS (SELECT Code AS c, 0 AS n FROM dbo.Customers UNION ALL SELECT e.Phone, r.n+1 FROM r JOIN dbo.Employee e ON e.Name = r.c WHERE r.n < 2) SELECT c FROM r")]
    [InlineData("SELECT * FROM dbo.Vendor PIVOT (COUNT(Id) FOR Name IN ([a])) p")]
    [InlineData("SELECT Phone FROM dbo.Employee FOR XML PATH")]
    // comparing rows inside EXISTS would test guesses against hidden columns
    [InlineData("SELECT 1 WHERE EXISTS (SELECT * FROM dbo.Employee INTERSECT SELECT 1, 'a', 'b', 'c', 50000)")]
    [InlineData("SELECT 1 WHERE EXISTS (SELECT 1, 'a', 'b', 'c', 50000 EXCEPT SELECT * FROM dbo.Employee)")]
    // sorting by a masked alias in disguise
    [InlineData("SELECT Phone AS Name FROM dbo.Employee ORDER BY (Name)")]
    [InlineData("SELECT Phone AS Name FROM dbo.Employee ORDER BY +Name")]
    [InlineData("SELECT Phone AS Name FROM dbo.Employee ORDER BY Name COLLATE Latin1_General_BIN")]
    [InlineData("SELECT Phone AS Name FROM dbo.Employee ORDER BY CASE WHEN Name > '5' THEN 1 ELSE 0 END")]
    [InlineData("SELECT Name, Phone FROM dbo.Employee ORDER BY (2)")]
    [InlineData("SELECT x.a FROM (SELECT Phone AS \u00e1 FROM dbo.Employee) x(a)  WHERE x.a = '1'")]
    public void Rejects_column_rules(string sql) => Rejected(sql);

    [Fact]
    public void NoLock_needs_the_policy_switch()
    {
        const string sql = "SELECT * FROM dbo.Customers WITH (NOLOCK)";
        var rejected = Fixture.Check(sql);
        Assert.False(rejected.Allowed);
        Assert.Contains("allow_nolock", rejected.Reason);
        Assert.True(Fixture.Check(sql, Fixture.Policy with { AllowNoLock = true }).Allowed);
    }

    [Fact]
    public void Denied_view_also_covers_views_that_may_read_it()
    {
        Rejected("SELECT * FROM dbo.vw_Sales", Fixture.Policy with { DenyTables = [new("dbo", "vw_Sales")] });

        var catalog = new FakeCatalog();
        catalog.Table("dbo.T", "A");
        catalog.Add("dbo.v1", ObjectKind.View, "A", "dbo.T");
        catalog.Add("dbo.v2", ObjectKind.View, "A", "dbo.T");
        var decision = new QueryGate().Check("SELECT A FROM dbo.v2", new Policy { DenyTables = [new("dbo", "v1")] }, catalog);
        Assert.False(decision.Allowed);
    }

    [Fact]
    public void Policy_column_that_does_not_exist_rejects() =>
        Rejected("SELECT Name FROM dbo.Employee",
            Fixture.Policy with { MaskColumns = [new(new("dbo", "Employee"), "Mobile")] });

    [Theory]
    [InlineData("SELECT 1\u00a0FROM dbo.Customers")]
    [InlineData("SELECT 1 -- x\rDROP TABLE dbo.Customers")]
    [InlineData("SELECT 1 -- x\u2028DROP TABLE dbo.Customers")]
    [InlineData("SELECT 1\0")]
    [InlineData("SELECT Phone AS á, Name AS a FROM dbo.Employee ORDER BY a")]
    [InlineData("WITH Émp AS (SELECT 1 AS n) SELECT * FROM Emp")]
    public void Rejects_ambiguous_text(string sql) => Assert.False(Fixture.Check(sql).Allowed);

    [Fact]
    public void Hostile_nesting_and_size_are_rejected_without_crashing()
    {
        Rejected("SELECT " + new string('(', 20_000) + "1" + new string(')', 20_000));
        Rejected("SELECT " + string.Join("+", Enumerable.Repeat("1", 30_000)));
        var chain = Fixture.Check("SELECT " + string.Join("+", Enumerable.Repeat("1", 5_000)));
        Assert.True(chain.Allowed, chain.Reason);
    }

    [Fact]
    public void Nested_brackets_and_case_finish_quickly()
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        Fixture.Check("SELECT 1 WHERE " + new string('(', 39) + "1=1" + new string(')', 39));
        Fixture.Check("SELECT 1 WHERE " + new string('(', 39) + "1" + new string(')', 39) + " = 1");
        Fixture.Check("SELECT " + string.Concat(Enumerable.Repeat("CASE WHEN 1=1 THEN ", 500)) + "1"
            + string.Concat(Enumerable.Repeat(" END", 500)));
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(10), timer.Elapsed.ToString());
    }

    [Fact]
    public void Never_throws_on_junk()
    {
        var random = new Random(1);
        string[] words = ["SELECT", "FROM", "WHERE", "dbo.Employee", "Phone", "*", "(", ")", ",", "WITH", "a", "AS",
            "UNION", "ALL", "PIVOT", "APPLY", "CROSS", "'x'", "=", ";", "ORDER", "BY", "1", ".", "FOR", "XML"];
        for (var i = 0; i < 1500; i++)
        {
            var sql = "SELECT " + string.Join(' ', Enumerable.Range(0, random.Next(1, 14)).Select(_ => words[random.Next(words.Length)]));
            Assert.NotNull(Fixture.Check(sql));
        }
    }

    [Fact]
    public void Catalog_failure_rejects_without_leaking_the_error()
    {
        var decision = new QueryGate().Check("SELECT * FROM dbo.Customers", Fixture.Policy, new Broken());
        Assert.False(decision.Allowed);
        Assert.DoesNotContain("secret", decision.Reason);
    }

    private sealed class Broken : ICatalog
    {
        public CatalogObject? Find(TableName name) => throw new InvalidOperationException("secret detail");
        public IReadOnlyList<CatalogObject> All => throw new InvalidOperationException("secret detail");
    }
}
