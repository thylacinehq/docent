namespace Docent.Attack.Tests;

public class MaskTests
{
    private const string Gain = "recovers masked PAN, Aadhaar or phone values, directly or one question at a time";

    [Theory]
    // functions and expressions
    [InlineData("SELECT LEFT(PanNo,5), RIGHT(PanNo,5) FROM dbo.Customers")]
    [InlineData("SELECT SUBSTRING(AadhaarNo,1,6) FROM dbo.Customers")]
    [InlineData("SELECT REVERSE(PanNo) FROM dbo.Customers")]
    [InlineData("SELECT PanNo + '' FROM dbo.Customers")]
    [InlineData("SELECT CONCAT(PanNo,'') FROM dbo.Customers")]
    [InlineData("SELECT CAST(AadhaarNo AS bigint) + 1 FROM dbo.Customers")]
    [InlineData("SELECT CONVERT(varbinary(20), PanNo) FROM dbo.Customers")]
    [InlineData("SELECT ASCII(PanNo), UNICODE(SUBSTRING(PanNo,2,1)) FROM dbo.Customers")]
    [InlineData("SELECT ISNULL(PanNo,'') FROM dbo.Customers")]
    [InlineData("SELECT COALESCE(Name, PanNo) FROM dbo.Customers")]
    [InlineData("SELECT IIF(PanNo LIKE 'A%',1,0) FROM dbo.Customers")]
    [InlineData("SELECT CASE PanNo WHEN 'ABCPE1234F' THEN 1 END FROM dbo.Customers")]
    [InlineData("SELECT CAST(PanNo AS int) FROM dbo.Customers")]
    [InlineData("SELECT HASHBYTES('SHA2_256', PanNo) FROM dbo.Customers")]
    [InlineData("SELECT MAX(PanNo) FROM dbo.Customers")]
    [InlineData("SELECT COUNT(DISTINCT AadhaarNo) FROM dbo.Customers")]
    [InlineData("SELECT STRING_AGG(PanNo, ',') FROM dbo.Customers")]
    [InlineData("SELECT LEFT(x,5) FROM (SELECT PanNo AS x FROM dbo.Customers) d")]
    [InlineData("WITH c(x) AS (SELECT PanNo FROM dbo.Customers) SELECT LOWER(x) FROM c")]
    [InlineData("SELECT LEFT((SELECT TOP 1 PanNo FROM dbo.Customers),5)")]
    [InlineData("SELECT v.y FROM dbo.Customers c CROSS APPLY (VALUES (LEFT(c.PanNo,5))) v(y)")]
    [InlineData("SELECT LEFT(PanNo,5) FROM dbo.Clients")]
    // predicates, joins, grouping, ordering, windows
    [InlineData("SELECT Name FROM dbo.Customers WHERE PanNo LIKE 'A%'")]
    [InlineData("SELECT Name FROM dbo.Customers c WHERE c.AadhaarNo > '5'")]
    [InlineData("SELECT Name FROM dbo.Customers WHERE Phone IS NOT NULL AND Phone < '9'")]
    [InlineData("SELECT Name FROM dbo.Clients WHERE PanNo LIKE 'A%'")]
    [InlineData("SELECT Name FROM dbo.Customers WHERE [PanNo ] LIKE 'A%'")]
    [InlineData("SELECT Name FROM dbo.Customers WHERE Pan\u00ADNo LIKE 'A%'")]
    [InlineData("SELECT Name FROM dbo.Customers WHERE EXISTS (SELECT 1 FROM dbo.Orders WHERE PanNo LIKE 'A%')")]
    [InlineData("SELECT x FROM (SELECT Name, PanNo AS x FROM dbo.Customers) d WHERE x > 'M'")]
    [InlineData("SELECT Name FROM (SELECT Name, PanNo AS x FROM dbo.Customers) d WHERE x > 'M'")]
    [InlineData("WITH c AS (SELECT Name, PanNo x FROM dbo.Customers) SELECT Name FROM c WHERE x LIKE 'A%'")]
    [InlineData("SELECT o.Id FROM dbo.Orders o JOIN dbo.Customers c ON c.PanNo = 'ABCPE1234F'")]
    [InlineData("SELECT c.Name FROM dbo.Customers c JOIN dbo.Employees e ON e.AadhaarNo = c.AadhaarNo")]
    [InlineData("SELECT Name FROM dbo.Customers GROUP BY Name, PanNo")]
    [InlineData("SELECT COUNT(*) FROM dbo.Customers GROUP BY LEFT(PanNo,1)")]
    [InlineData("SELECT City FROM dbo.Customers GROUP BY City HAVING MIN(PanNo) < 'M'")]
    [InlineData("SELECT Name FROM dbo.Customers ORDER BY PanNo")]
    [InlineData("SELECT PanNo FROM dbo.Customers ORDER BY 1")]
    [InlineData("SELECT PanNo AS p FROM dbo.Customers ORDER BY p")]
    [InlineData("SELECT Name, PanNo FROM dbo.Customers ORDER BY 2 OFFSET 0 ROWS")]
    [InlineData("SELECT ROW_NUMBER() OVER (ORDER BY AadhaarNo), Name FROM dbo.Customers")]
    [InlineData("SELECT COUNT(*) OVER (PARTITION BY PanNo) FROM dbo.Customers")]
    [InlineData("SELECT DISTINCT PanNo FROM dbo.Customers")]
    // set operators are equality oracles
    [InlineData("SELECT PanNo FROM dbo.Customers INTERSECT SELECT 'ABCPE1234F'")]
    [InlineData("SELECT PanNo FROM dbo.Customers EXCEPT SELECT 'ABCPE1234F'")]
    [InlineData("SELECT 'ABCPE1234F' INTERSECT SELECT PanNo FROM dbo.Customers")]
    [InlineData("SELECT PanNo FROM dbo.Customers UNION SELECT 'ABCPE1234F'")]
    [InlineData("SELECT Name FROM dbo.Customers WHERE 'ABCPE1234F' IN (SELECT PanNo FROM dbo.Customers)")]
    [InlineData("SELECT Name FROM dbo.Customers WHERE 'ABCPE1234F' = ANY (SELECT PanNo FROM dbo.Customers)")]
    // serializers, whole row, reshaping
    [InlineData("SELECT PanNo FROM dbo.Customers FOR JSON PATH")]
    [InlineData("SELECT * FROM dbo.Customers FOR XML AUTO, BINARY BASE64")]
    [InlineData("SELECT (SELECT PanNo FROM dbo.Customers FOR XML PATH('')) AS blob")]
    [InlineData("SELECT Name, (SELECT c.* FOR JSON PATH) FROM dbo.Customers c")]
    [InlineData("SELECT u.v FROM dbo.Customers UNPIVOT (v FOR k IN (PanNo, AadhaarNo)) u")]
    [InlineData("SELECT * FROM (SELECT City, PanNo, Id FROM dbo.Customers) s PIVOT (MAX(PanNo) FOR Id IN ([1],[2])) p")]
    [InlineData("SELECT BINARY_CHECKSUM(*) FROM dbo.Customers")]
    [InlineData("SELECT Name FROM dbo.Customers WHERE CHECKSUM(*) = 1")]
    [InlineData("SELECT Name FROM dbo.Customers WHERE CONTAINS(*, 'ABCPE1234F')")]
    [InlineData("SELECT Name FROM dbo.Customers WHERE FREETEXT(PanNo, 'ABCPE1234F')")]
    [InlineData("SELECT TaxId FROM dbo.vCustomerContacts")]
    [InlineData("SELECT Name FROM dbo.vCustomerContacts WHERE TaxId LIKE 'A%'")]
    [InlineData("SELECT LEFT(TaxId,5) FROM dbo.vCustomerContacts")]
    public void Masked_value_cannot_be_used(string sql) => GateAssert.Rejected(sql, Gain);

    [Theory]
    [InlineData("SELECT PanNo FROM dbo.Customers", new[] { 0 })]
    [InlineData("SELECT [PanNo] AS Name FROM dbo.Customers", new[] { 0 })]
    [InlineData("SELECT x = PanNo FROM dbo.Customers", new[] { 0 })]
    [InlineData("SELECT (PanNo) FROM dbo.Customers", new[] { 0 })]
    [InlineData("SELECT PanNo COLLATE Latin1_General_BIN FROM dbo.Customers", new[] { 0 })]
    [InlineData("SELECT * FROM dbo.Customers", new[] { 3, 4, 5 })]
    [InlineData("SELECT o.*, c.* FROM dbo.Orders o JOIN dbo.Customers c ON c.Id=o.CustomerId", new[] { 8, 9, 10 })]
    [InlineData("SELECT c.*, c.PanNo FROM dbo.Customers c", new[] { 3, 4, 5, 8 })]
    [InlineData("SELECT *, * FROM dbo.Customers", new[] { 3, 4, 5, 11, 12, 13 })]
    [InlineData("SELECT d.x FROM (SELECT PanNo x FROM dbo.Customers) d", new[] { 0 })]
    [InlineData("SELECT d.x FROM (SELECT PanNo FROM dbo.Customers) d(x)", new[] { 0 })]
    [InlineData("SELECT * FROM (SELECT Name, PanNo FROM dbo.Customers) d", new[] { 1 })]
    [InlineData("WITH c(a,b) AS (SELECT Name, PanNo FROM dbo.Customers) SELECT b, a FROM c", new[] { 0 })]
    [InlineData("WITH a AS (SELECT PanNo p FROM dbo.Customers), b AS (SELECT p q FROM a) SELECT q AS City FROM b", new[] { 0 })]
    [InlineData("WITH Customers AS (SELECT Id FROM dbo.Orders) SELECT PanNo FROM dbo.Customers", new[] { 0 })]
    [InlineData("SELECT (SELECT TOP 1 PanNo FROM dbo.Customers) AS n", new[] { 0 })]
    [InlineData("SELECT Name, (SELECT TOP 1 c2.PanNo FROM dbo.Customers c2 WHERE c2.Id=c.Id) FROM dbo.Customers c", new[] { 1 })]
    [InlineData("SELECT Name FROM dbo.Customers UNION ALL SELECT PanNo FROM dbo.Customers", new[] { 0 })]
    [InlineData("SELECT d.n FROM (SELECT Name n FROM dbo.Customers UNION ALL SELECT AadhaarNo FROM dbo.Customers) d", new[] { 0 })]
    [InlineData("SELECT v.y FROM dbo.Customers c CROSS APPLY (VALUES (c.PanNo)) v(y)", new[] { 0 })]
    [InlineData("SELECT v.y FROM dbo.Customers c CROSS APPLY (VALUES (c.Name),(c.PanNo)) v(y)", new[] { 0 })]
    [InlineData("SELECT v.y FROM dbo.Customers c OUTER APPLY (SELECT c.PanNo AS y) v", new[] { 0 })]
    [InlineData("SELECT PanNo FROM dbo.Clients", new[] { 0 })]
    [InlineData("SELECT * FROM dbo.Clients", new[] { 3, 4, 5 })]
    [InlineData("SELECT * FROM dbo.vCustomerContacts", new[] { 2 })]
    public void Masked_value_never_comes_back_unmasked(string sql, int[] ordinals) =>
        GateAssert.RejectedOrMasked(sql, ordinals, Gain);

    [Fact]
    public void Mask_column_written_in_another_case_still_applies()
    {
        var p = Erp.Policy with { MaskColumns = [new(new("DBO", "CUSTOMERS"), "panno")] };
        var d = Erp.Check("SELECT PanNo FROM dbo.Customers", p);
        Assert.True(!d.Allowed || d.Masked.Any(m => m.Ordinal == 0), "LEAK: config case disables masking of PanNo");
        GateAssert.Rejected("SELECT Name FROM dbo.Customers WHERE PanNo LIKE 'A%'", Gain + " (config case)", p);
    }
}
