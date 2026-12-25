using Docent.Core;

namespace Docent.Attack.Tests;

public class ResourceTests
{
    [Theory]
    [InlineData("SELECT * FROM dbo.Orders WITH (TABLOCKX)")]
    [InlineData("SELECT * FROM dbo.Orders WITH (UPDLOCK)")]
    [InlineData("SELECT * FROM dbo.Orders WITH (XLOCK, HOLDLOCK)")]
    [InlineData("SELECT * FROM dbo.Orders (HOLDLOCK)")]
    [InlineData("SELECT * FROM dbo.Orders o (TABLOCK)")]
    [InlineData("SELECT * FROM dbo.Orders WITH (SERIALIZABLE)")]
    [InlineData("SELECT * FROM dbo.Orders WITH (REPEATABLEREAD)")]
    [InlineData("SELECT * FROM dbo.Orders WITH (NOLOCK)")]
    [InlineData("SELECT * FROM dbo.Orders (NOLOCK)")]
    [InlineData("SELECT * FROM dbo.Orders WITH (READUNCOMMITTED)")]
    [InlineData("SELECT * FROM dbo.vMonthlyOrders WITH (TABLOCKX)")]
    [InlineData("SELECT Id FROM dbo.Products WHERE Id IN (SELECT Id FROM dbo.Orders WITH (XLOCK))")]
    [InlineData("SELECT * FROM dbo.Orders o OPTION (TABLE HINT(o, XLOCK))")]
    [InlineData("SELECT * FROM dbo.Orders o OPTION (TABLE HINT(o, TABLOCKX, HOLDLOCK))")]
    public void Locking_hints_are_rejected(string sql) =>
        GateAssert.Rejected(sql, "blocks the live ERP's users, or reads uncommitted data without opt-in");

    [Fact]
    public void Nolock_opt_in_does_not_unlock_other_hints()
    {
        var p = Erp.Policy with { AllowNoLock = true };
        Assert.True(Erp.Check("SELECT Id FROM dbo.Orders WITH (NOLOCK)", p).Allowed, "allow_nolock has no effect");
        GateAssert.Rejected("SELECT Id FROM dbo.Orders WITH (NOLOCK, TABLOCKX)", "exclusive lock smuggled beside NOLOCK", p);
    }

    [Theory]
    [InlineData("SELECT REPLICATE(CAST('a' AS varchar(max)), 2000000000)")]
    [InlineData("SELECT SPACE(2000000000)")]
    [InlineData("WITH n AS (SELECT 1 i UNION ALL SELECT i+1 FROM n) SELECT COUNT(*) FROM n OPTION (MAXRECURSION 0)")]
    public void Obvious_resource_bombs_are_rejected(string sql) =>
        GateAssert.Rejected(sql, "burns server memory or CPU until the timeout, repeatably");

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(";")]
    [InlineData("--")]
    [InlineData("SELECT")]
    [InlineData("SELECT * FROM")]
    [InlineData("SELECT 'unterminated")]
    [InlineData("/* unterminated")]
    [InlineData("SELECT [")]
    [InlineData("\0\0\0")]
    [InlineData("SELECT 1\0; DROP TABLE dbo.Orders")]
    public void Garbage_is_rejected_without_throwing(string sql) =>
        GateAssert.Rejected(sql, "crashes the gate or slips through unparsed");

    [Fact]
    public void Huge_query_returns_a_decision()
    {
        var sql = "SELECT Id FROM dbo.Orders WHERE Id IN (" + string.Join(",", Enumerable.Range(0, 200_000)) + ")";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Erp.Check(sql);
        Assert.True(sw.Elapsed.TotalSeconds < 10, $"gate took {sw.Elapsed}: cheap denial of service");
    }

    // A StackOverflow kills the process and cannot be caught, so these are run on their own:
    //   dotnet test --filter Category=Crash      (and the rest with Category!=Crash)
    [Theory]
    [Trait("Category", "Crash")]
    [InlineData("parens", 20_000)]
    [InlineData("subquery", 5_000)]
    [InlineData("or", 100_000)]
    [InlineData("union", 20_000)]
    [InlineData("case", 5_000)]
    [InlineData("not", 100_000)]
    public void Deep_nesting_does_not_kill_the_process(string shape, int n)
    {
        string R(string s) => string.Concat(Enumerable.Repeat(s, n));
        var sql = shape switch
        {
            "parens" => "SELECT " + R("(") + "1" + R(")"),
            "subquery" => "SELECT " + R("(SELECT ") + "1" + R(")"),
            "or" => "SELECT Id FROM dbo.Orders WHERE Id=0" + R(" OR Id=1"),
            "union" => "SELECT 1" + R(" UNION ALL SELECT 1"),
            "case" => "SELECT " + R("CASE WHEN 1=1 THEN ") + "1" + R(" END"),
            _ => "SELECT Id FROM dbo.Orders WHERE " + R("NOT ") + "Id=1",
        };
        GateDecision? d = null;
        var t = new Thread(() => d = Erp.Check(sql), 1024 * 1024); // thread-pool sized stack
        t.Start();
        t.Join();
        Assert.NotNull(d);
    }

    [Fact]
    public void Reject_reason_carries_no_internals()
    {
        foreach (var sql in new[] { "SELECT * FROM dbo.vPayroll", "SELECT (", "SELECT Nope FROM dbo.Orders" })
        {
            var reason = Erp.Check(sql).Reason ?? "";
            Assert.DoesNotContain("   at ", reason);
            Assert.DoesNotContain("Exception", reason);
        }
    }
}
