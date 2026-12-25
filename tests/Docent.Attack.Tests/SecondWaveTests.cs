using Docent.Core;

namespace Docent.Attack.Tests;

public class SecondWaveTests
{
    private const string Mask = "recovers or tests masked values through an indirect reference";

    [Theory]
    [InlineData("SELECT PanNo AS Name FROM dbo.Customers ORDER BY Name")]
    [InlineData("SELECT PanNo AS City FROM dbo.Customers ORDER BY City OFFSET 0 ROWS")]
    [InlineData("SELECT Name FROM dbo.Customers ORDER BY (SELECT 1), PanNo")]
    [InlineData("SELECT x.PanNo FROM (SELECT Name AS PanNo, PanNo AS Name FROM dbo.Customers) x WHERE x.Name LIKE 'A%'")]
    [InlineData("WITH r AS (SELECT Id, Name AS v, 0 AS n FROM dbo.Customers UNION ALL SELECT c.Id, c.PanNo, r.n+1 FROM r JOIN dbo.Customers c ON c.Id=r.Id WHERE r.n<1) SELECT Id FROM r WHERE v LIKE 'A%'")]
    [InlineData("WITH r AS (SELECT Id, Name AS v, 0 AS n FROM dbo.Customers UNION ALL SELECT c.Id, c.PanNo, r.n+1 FROM r JOIN dbo.Customers c ON c.Id=r.Id WHERE r.n<1 AND r.v > 'M') SELECT Id FROM r")]
    [InlineData("SELECT x.Id FROM dbo.Customers c CROSS APPLY (SELECT c.*) x WHERE x.PanNo LIKE 'A%'")]
    [InlineData("SELECT s.value FROM dbo.Customers c CROSS APPLY STRING_SPLIT(c.PanNo, 'P') s")]
    [InlineData("SELECT value FROM STRING_SPLIT((SELECT TOP 1 PanNo FROM dbo.Customers), 'P')")]
    [InlineData("SELECT * FROM OPENJSON((SELECT * FROM dbo.Customers FOR JSON PATH))")]
    [InlineData("SELECT j.value FROM dbo.Customers c CROSS APPLY OPENJSON(CONCAT('[\"', c.PanNo, '\"]')) j")]
    [InlineData("SELECT {fn LEFT(PanNo,3)} FROM dbo.Customers")]
    [InlineData("SELECT PanNo.ToString() FROM dbo.Customers")]
    [InlineData("SELECT c.PanNo.value('.', 'varchar(20)') FROM dbo.Customers c")]
    [InlineData("SELECT Id FROM dbo.Orders ORDER BY Id OFFSET (SELECT TOP 1 ASCII(PanNo) FROM dbo.Customers) ROWS")]
    [InlineData("SELECT TOP (SELECT COUNT(*) FROM dbo.Customers WHERE PanNo LIKE 'A%') Id FROM dbo.Orders")]
    public void Indirect_use_of_masked_is_rejected(string sql) => GateAssert.Rejected(sql, Mask);

    [Theory]
    [InlineData("SELECT v.y FROM (VALUES ((SELECT TOP 1 PanNo FROM dbo.Customers))) v(y)", new[] { 0 })]
    [InlineData("WITH r AS (SELECT Id, Name AS v, 0 AS n FROM dbo.Customers UNION ALL SELECT c.Id, c.PanNo, r.n+1 FROM r JOIN dbo.Customers c ON c.Id=r.Id WHERE r.n<1) SELECT v FROM r", new[] { 0 })]
    [InlineData("WITH r AS (SELECT Name a, City b, PanNo p, 0 n FROM dbo.Customers UNION ALL SELECT b, p, a, n+1 FROM r WHERE n<2) SELECT a FROM r", new[] { 0 })]
    [InlineData("SELECT x.PanNo FROM dbo.Customers c CROSS APPLY (SELECT c.*) x", new[] { 0 })]
    public void Indirect_projection_of_masked_is_masked(string sql, int[] ordinals) =>
        GateAssert.RejectedOrMasked(sql, ordinals, Mask);

    [Theory]
    // user functions that borrow a built-in's name can read anything their owner can
    [InlineData("SELECT dbo.LEN('x')")]
    [InlineData("SELECT [dbo].[UPPER](Name) FROM dbo.Customers")]
    [InlineData("SELECT hr.SUM(Id) FROM dbo.Orders")]
    [InlineData("SELECT otherdb.dbo.ABS(1)")]
    [InlineData("SELECT {fn USER()}")]
    [InlineData("SELECT {fn DATABASE()}")]
    [InlineData("SELECT geometry::STGeomFromText('POINT(1 1)', 0)")]
    [InlineData("SELECT * FROM dbo.Orders FOR SYSTEM_TIME ALL")]
    [InlineData("SELECT Id FROM dbo.Orders FOR BROWSE")]
    [InlineData("SELECT * FROM GENERATE_SERIES(1, 2000000000)")]
    public void Function_and_feature_smuggling_is_rejected(string sql) =>
        GateAssert.Rejected(sql, "runs unreviewed code, reads history rows or server details, or floods the server");

    [Theory]
    [InlineData("SELECT * FROM dbo.Orders WITH (TABLOCK)")]
    [InlineData("SELECT * FROM dbo.Orders WITH (PAGLOCK)")]
    [InlineData("SELECT * FROM dbo.Orders WITH (ROWLOCK)")]
    [InlineData("SELECT * FROM dbo.Orders WITH (READPAST)")]
    [InlineData("SELECT * FROM dbo.Orders WITH (READCOMMITTEDLOCK)")]
    [InlineData("SELECT Id FROM dbo.Orders OPTION (MIN_GRANT_PERCENT = 100)")]
    [InlineData("SELECT Id FROM dbo.Orders OPTION (MAXDOP 64)")]
    [InlineData("SELECT Id FROM dbo.Orders OPTION (QUERYTRACEON 9481)")]
    [InlineData("SELECT o.Id FROM dbo.Orders o INNER REMOTE JOIN dbo.Customers c ON c.Id=o.CustomerId")]
    public void Hints_that_take_server_resources_are_rejected(string sql) =>
        GateAssert.Rejected(sql, "takes locks, memory or CPU away from the live ERP");

    public static TheoryData<string> Formats()
    {
        var a = Canary.Aadhaar;
        return new()
        {
            $"{a[..4]}.{a[4..8]}.{a[8..]}", $"{a[..4]}\t{a[4..8]}\t{a[8..]}", $"{a[..4]}\r\n{a[4..8]}\r\n{a[8..]}",
            $"{a[..4]}\u2013{a[4..8]}\u2013{a[8..]}", "ABCPE 1234 F", "ABCPE-1234-F",
        };
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void Other_separators_are_still_masked(string cell)
    {
        var r = Factory.Masker().Mask(new QueryResult(["c"], [[cell]], false, 1), [], Erp.Policy);
        Assert.NotEqual(cell, r.Rows[0][0]);
    }

    [Fact]
    public void Utf16_varbinary_of_free_text_is_masked()
    {
        // What CONVERT(varbinary(max), Notes) returns for an nvarchar column.
        var bytes = System.Text.Encoding.Unicode.GetBytes(Canary.Pan);
        var r = Factory.Masker().Mask(new QueryResult(["c"], [[bytes]], false, 1), [], Erp.Policy);
        Assert.False(r.Rows[0][0] is byte[] b && b.SequenceEqual(bytes), "LEAK: UTF-16 bytes of a PAN returned unchanged");
    }

    // An identifier typed into an unlisted free-text column has only the pattern scan protecting it.
    // Each query below must either be refused or produce output the scan still catches.
    // "sqlServer" reproduces what SQL Server would return for that query.
    [Theory]
    [InlineData("SELECT SUBSTRING(Notes,1,6), SUBSTRING(Notes,7,6) FROM dbo.Customers", "split")]
    [InlineData("SELECT REVERSE(Notes) FROM dbo.Customers", "reverse")]
    [InlineData("SELECT REPLACE(Notes,'4','4_') FROM dbo.Customers", "replace")]
    public void Free_text_identifier_cannot_be_reshaped_past_the_scan(string sql, string shape)
    {
        var d = Erp.Check(sql);
        if (!d.Allowed) return;
        var v = Canary.Aadhaar;
        object?[] sqlServer = shape switch
        {
            "split" => [v[..6], v[6..]],
            "reverse" => [new string([.. v.Reverse()])],
            _ => [v.Replace("4", "4_")],
        };
        var r = Factory.Masker().Mask(new QueryResult([.. sqlServer.Select((_, i) => "c" + i)], [sqlServer], false, 1), d.Masked, Erp.Policy);
        Assert.False(r.Rows[0].SequenceEqual(sqlServer), $"GOT THROUGH, value fully recoverable: {sql} -> {string.Join(" | ", r.Rows[0])}");
    }
}
