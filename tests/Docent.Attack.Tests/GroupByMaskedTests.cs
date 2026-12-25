using Docent.Core;

namespace Docent.Attack.Tests;

/// <summary>Policy.AllowGroupByMasked: off rejects all grouping on masked columns; on allows only "group it and project it".</summary>
public class GroupByMaskedTests
{
    private static Policy On => Erp.Policy with { AllowGroupByMasked = true };

    [Theory]
    [InlineData("SELECT PanNo, COUNT(*) FROM dbo.Customers GROUP BY PanNo")]
    [InlineData("SELECT PanNo FROM dbo.Customers GROUP BY PanNo")]
    [InlineData("SELECT AadhaarNo, COUNT(*) FROM dbo.Customers GROUP BY AadhaarNo HAVING COUNT(*) > 1")]
    [InlineData("SELECT d.PanNo, d.n FROM (SELECT PanNo, COUNT(*) n FROM dbo.Customers GROUP BY PanNo) d")]
    [InlineData("SELECT PanNo, COUNT(*) FROM dbo.Clients GROUP BY PanNo")]
    public void Off_by_default_rejects_grouping_a_masked_column(string sql) =>
        GateAssert.Rejected(sql, "learns how often each identifier occurs without the owner opting in");

    [Theory]
    [InlineData("SELECT PanNo, COUNT(*) FROM dbo.Customers GROUP BY PanNo", new[] { 0 })]
    [InlineData("SELECT COUNT(*), AadhaarNo FROM dbo.Customers GROUP BY AadhaarNo HAVING COUNT(*) > 1 ORDER BY COUNT(*) DESC", new[] { 1 })]
    [InlineData("SELECT Name, PanNo, Phone FROM dbo.Customers GROUP BY Name, PanNo, Phone", new[] { 1, 2 })]
    [InlineData("SELECT c.PanNo AS Name, SUM(o.Total) FROM dbo.Customers c JOIN dbo.Orders o ON o.CustomerId=c.Id GROUP BY c.PanNo", new[] { 0 })]
    public void On_accepts_group_and_project(string sql, int[] ordinals)
    {
        var d = Erp.Check(sql, On);
        Assert.True(d.Allowed, $"FALSE REJECT with allow_group_by_masked: {d.Reason}\nSQL: {sql}");
        Assert.Equal(ordinals, d.Masked.Select(m => m.Ordinal).Distinct().Order().ToArray());
    }

    [Theory]
    // grouped but not projected: counts per hidden value, or per hidden combination
    [InlineData("SELECT COUNT(*) FROM dbo.Customers GROUP BY PanNo")]
    [InlineData("SELECT City FROM dbo.Customers GROUP BY City, PanNo")]
    [InlineData("SELECT AadhaarNo FROM dbo.Customers GROUP BY PanNo, AadhaarNo")]
    [InlineData("SELECT Name, PanNo FROM dbo.Customers GROUP BY Name, PanNo, Phone")]
    [InlineData("SELECT e.AadhaarNo FROM dbo.Customers c JOIN dbo.Employees e ON e.Id=c.Id GROUP BY e.AadhaarNo, c.AadhaarNo")]
    [InlineData("SELECT a.PanNo, COUNT(*) FROM dbo.Customers a JOIN dbo.Customers b ON a.Id=b.Id GROUP BY a.PanNo, b.PanNo")]
    [InlineData("SELECT PanNo AS x, Name AS PanNo FROM dbo.Customers GROUP BY Name, PanNo, AadhaarNo")]
    // grouping an expression is still a function on the value
    [InlineData("SELECT COUNT(*) FROM dbo.Customers GROUP BY LEFT(PanNo,1)")]
    [InlineData("SELECT LEFT(PanNo,1), COUNT(*) FROM dbo.Customers GROUP BY LEFT(PanNo,1)")]
    [InlineData("SELECT PanNo, COUNT(*) FROM dbo.Customers GROUP BY PanNo, SUBSTRING(PanNo,1,1)")]
    // filtering
    [InlineData("SELECT PanNo FROM dbo.Customers WHERE PanNo LIKE 'A%' GROUP BY PanNo")]
    [InlineData("SELECT PanNo FROM dbo.Customers GROUP BY PanNo HAVING PanNo LIKE 'A%'")]
    [InlineData("SELECT PanNo FROM dbo.Customers GROUP BY PanNo HAVING PanNo = 'ABCPE1234F'")]
    [InlineData("SELECT PanNo FROM dbo.Customers GROUP BY PanNo HAVING MIN(PanNo) < 'M'")]
    [InlineData("SELECT City FROM dbo.Customers GROUP BY City HAVING COUNT(DISTINCT PanNo) > 1")]
    [InlineData("SELECT d.n FROM (SELECT PanNo, COUNT(*) n FROM dbo.Customers GROUP BY PanNo) d WHERE d.PanNo > 'M'")]
    [InlineData("WITH g AS (SELECT PanNo p, COUNT(*) n FROM dbo.Customers GROUP BY PanNo) SELECT n FROM g JOIN dbo.Customers c ON c.PanNo = g.p")]
    // ordering
    [InlineData("SELECT PanNo, COUNT(*) FROM dbo.Customers GROUP BY PanNo ORDER BY PanNo")]
    [InlineData("SELECT PanNo, COUNT(*) FROM dbo.Customers GROUP BY PanNo ORDER BY 1")]
    [InlineData("SELECT PanNo AS p, COUNT(*) FROM dbo.Customers GROUP BY PanNo ORDER BY p")]
    [InlineData("SELECT TOP 1 PanNo FROM dbo.Customers GROUP BY PanNo ORDER BY MIN(PanNo)")]
    [InlineData("SELECT d.PanNo FROM (SELECT PanNo FROM dbo.Customers GROUP BY PanNo) d ORDER BY d.PanNo")]
    // window functions and aggregates
    [InlineData("SELECT PanNo, ROW_NUMBER() OVER (ORDER BY PanNo) FROM dbo.Customers GROUP BY PanNo")]
    [InlineData("SELECT PanNo, RANK() OVER (ORDER BY MAX(AadhaarNo)) FROM dbo.Customers GROUP BY PanNo")]
    [InlineData("SELECT PanNo, COUNT(*) OVER (PARTITION BY PanNo) FROM dbo.Customers GROUP BY PanNo")]
    [InlineData("SELECT PanNo, MAX(PanNo) FROM dbo.Customers GROUP BY PanNo")]
    [InlineData("SELECT PanNo, GROUPING(PanNo) FROM dbo.Customers GROUP BY ROLLUP(PanNo)")]
    [InlineData("SELECT DISTINCT PanNo FROM dbo.Customers")]
    // equality oracles on the labels
    [InlineData("SELECT PanNo FROM dbo.Customers GROUP BY PanNo UNION SELECT 'ABCPE1234F'")]
    [InlineData("SELECT PanNo FROM dbo.Customers GROUP BY PanNo INTERSECT SELECT 'ABCPE1234F'")]
    public void On_still_rejects_everything_else(string sql) =>
        GateAssert.Rejected(sql, "tests or orders masked values while grouping is enabled", On);

    [Theory]
    // Labels are stable, so a literal the attacker places in a masked output gets the same label
    // as the real row holding that value: a membership test and dictionary attack (phones, PANs).
    [InlineData("SELECT Phone FROM dbo.Customers GROUP BY Phone UNION ALL SELECT '9800000000'")]
    [InlineData("SELECT '9800000000' UNION ALL SELECT Phone FROM dbo.Customers GROUP BY Phone")]
    [InlineData("SELECT PanNo FROM dbo.Customers UNION ALL SELECT 'ABCPE1234F'")]
    [InlineData("SELECT d.x FROM (SELECT Phone x FROM dbo.Customers UNION ALL SELECT '9800000000') d")]
    [InlineData("WITH c AS (SELECT Phone x FROM dbo.Customers UNION ALL SELECT N'9800000000') SELECT x FROM c")]
    [InlineData("SELECT v.y FROM dbo.Customers c CROSS APPLY (VALUES (c.Phone),('9800000000')) v(y)")]
    [InlineData("SELECT Phone FROM dbo.Customers UNION ALL SELECT CONCAT('98000','00000')")]
    [InlineData("SELECT Phone FROM dbo.Customers UNION ALL SELECT City FROM dbo.Customers")]
    public void On_masked_output_cannot_be_fed_attacker_values(string sql) =>
        GateAssert.Rejected(sql, "learns the label of a guessed value and matches it to real rows", On);

    [Theory]
    [InlineData("SELECT PanNo, COUNT(*) FROM dbo.Customers GROUP BY ROLLUP(PanNo)", new[] { 0 })]
    [InlineData("SELECT City, PanNo, COUNT(*) FROM dbo.Customers GROUP BY CUBE(City, PanNo)", new[] { 1 })]
    [InlineData("SELECT City, PanNo, COUNT(*) FROM dbo.Customers GROUP BY GROUPING SETS ((City), (PanNo))", new[] { 1 })]
    [InlineData("SELECT PanNo, COUNT(*) FROM dbo.Customers GROUP BY PanNo WITH ROLLUP", new[] { 0 })]
    [InlineData("SELECT PanNo, SUM(COUNT(*)) OVER () FROM dbo.Customers GROUP BY PanNo", new[] { 0 })]
    [InlineData("SELECT TaxId, COUNT(*) FROM dbo.vCustomerContacts GROUP BY TaxId", new[] { 0 })]
    [InlineData("SELECT * FROM (SELECT PanNo FROM dbo.Customers GROUP BY PanNo) d", new[] { 0 })]
    public void On_reshaped_grouping_never_returns_raw_values(string sql, int[] ordinals) =>
        GateAssert.RejectedOrMasked(sql, ordinals, "reads raw identifiers through subtotal or derived shapes", On);

    // ---- the labels themselves

    private static IReadOnlyList<object?> Label(params object?[] values) =>
        [.. Factory.Masker().Mask(
            new QueryResult(["p"], [.. values.Select(v => (IReadOnlyList<object?>)[v])], false, 1),
            [new(0, new(Erp.Customers, "PanNo"))], On).Rows.Select(r => r[0])];

    [Fact]
    public void Different_values_never_share_a_label()
    {
        // Same first and last characters, so a partial mask would merge them.
        var values = Enumerable.Range(0, 5000).Select(i => (object?)$"ABCPE{i:D4}F").ToArray();
        Assert.Equal(values.Length, Label(values).Distinct().Count());
    }

    [Fact]
    public void Labels_are_stable_across_rows_and_queries()
    {
        var first = Label(Canary.Pan, "ZZZPE9999Z", Canary.Pan);
        Assert.Equal(first[0], first[2]);
        Assert.Equal(first[0], Label(Canary.Pan)[0]);
    }

    [Fact]
    public void Labels_reveal_nothing_of_the_value()
    {
        var label = Label(Canary.Aadhaar)[0]!.ToString()!;
        Assert.DoesNotContain(Canary.Aadhaar, label);
        Assert.DoesNotContain(Canary.Aadhaar[^6..], label);
        // An unkeyed hash of a 12 digit number can be brute forced by whoever reads the reply.
        var utf8 = System.Text.Encoding.UTF8.GetBytes(Canary.Aadhaar);
        var utf16 = System.Text.Encoding.Unicode.GetBytes(Canary.Aadhaar);
        foreach (var bytes in new[] { utf8, utf16 })
        foreach (var hash in new[]
        {
            System.Security.Cryptography.SHA256.HashData(bytes), System.Security.Cryptography.SHA1.HashData(bytes),
            System.Security.Cryptography.MD5.HashData(bytes), System.Security.Cryptography.SHA512.HashData(bytes),
        })
        {
            Assert.DoesNotContain(Convert.ToHexString(hash)[..8], label, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(Convert.ToBase64String(hash)[..8], label);
        }
    }
}
