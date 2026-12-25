using Docent.Core;

namespace Docent.Gate.Tests;

/// <summary>Normal reporting SQL. A rejection here is a defect.</summary>
public class AcceptTests
{
    public static TheoryData<string> Queries =>
    [
        """
        WITH inv AS (
          SELECT h.CustCode, h.DocNo, h.DocDate, h.NetAmt - ISNULL(r.PaidAmt,0) AS Bal
          FROM dbo.TBL_SI_HDR h WITH (NOLOCK)
          LEFT JOIN dbo.TBL_RCPT_ALLOC r ON r.DocNo = h.DocNo
          WHERE h.Status <> 'X'
        )
        SELECT TOP (50) CustCode, SUM(Bal) AS Overdue,
               ROW_NUMBER() OVER (ORDER BY SUM(Bal) DESC) AS Rnk
        FROM inv WHERE DATEDIFF(day, DocDate, GETDATE()) > 90
        GROUP BY CustCode HAVING SUM(Bal) > 0
        """,
        "SELECT TRY_CAST(Qty AS decimal(18,2)) AS q, TRY_CONVERT(date, '2026-12-01') AS d FROM dbo.StockLedger",
        "SELECT CustCode, STRING_AGG(DocNo, ',') WITHIN GROUP (ORDER BY DocNo) FROM dbo.TBL_SI_HDR GROUP BY CustCode",
        "SELECT c.Name, x.LastDoc FROM dbo.Customers c CROSS APPLY (SELECT TOP 1 DocNo AS LastDoc FROM dbo.TBL_SI_HDR h WHERE h.CustCode = c.Code ORDER BY DocDate DESC) x",
        "SELECT * FROM (SELECT Branch, MONTH(DocDate) m, NetAmt FROM dbo.TBL_SI_HDR) s PIVOT (SUM(NetAmt) FOR m IN ([1],[2],[3])) p",
        "SELECT Code FROM dbo.Customers UNION ALL SELECT Code FROM dbo.Suppliers EXCEPT SELECT Code FROM dbo.Blocked",
        "SELECT ItemCode, Qty FROM dbo.StockLedger ORDER BY ItemCode OFFSET 20 ROWS FETCH NEXT 20 ROWS ONLY",
        "SELECT IIF(NetAmt > 0, 'Dr', 'Cr') AS Side, FORMAT(DocDate, 'yyyy-MM') AS Ym, EOMONTH(DocDate) AS MonthEnd FROM dbo.TBL_SI_HDR",
        "SELECT CASE WHEN Qty < ReorderLvl THEN 'LOW' ELSE 'OK' END AS s, COALESCE(Uom,'NOS') FROM dbo.Items",
        "SELECT h.DocNo, d.[LineNo], d.Amt FROM dbo.TBL_SI_HDR AS h INNER JOIN dbo.TBL_SI_DTL AS d ON d.DocNo = h.DocNo AND d.Branch = h.Branch WHERE h.DocDate BETWEEN '2026-11-01' AND '2026-11-30'",
        "SELECT Branch, SUM(NetAmt) FROM dbo.TBL_SI_HDR GROUP BY ROLLUP (Branch)",
        "SELECT [Cust Name], [GST No] FROM [dbo].[Customer Master]",
        "WITH r AS (SELECT Id, ParentId, 0 AS lvl FROM dbo.Accounts WHERE ParentId IS NULL UNION ALL SELECT a.Id, a.ParentId, r.lvl+1 FROM dbo.Accounts a JOIN r ON a.ParentId = r.Id) SELECT * FROM r OPTION (MAXRECURSION 50)",
        "SELECT LAG(NetAmt) OVER (PARTITION BY CustCode ORDER BY DocDate) AS Prev FROM dbo.TBL_SI_HDR",
        "SELECT N'ಕನ್ನಡ' AS t, CONCAT_WS('-', Branch, DocNo) FROM dbo.TBL_SI_HDR",
        "SELECT * FROM dbo.Customers; --",
        "SELECT 1",
        "SELECT /* month end\r\n */ DocNo FROM TBL_SI_HDR -- note\r\nWHERE DocDate >= DATEADD(month, DATEDIFF(month, 0, GETDATE()), 0)\r\n",
        "SELECT DATEPART(yyyy, DocDate) y, DATENAME(month, DocDate) n, COUNT(*) c, COUNT(DISTINCT CustCode) FROM dbo.TBL_SI_HDR GROUP BY DATEPART(yyyy, DocDate), DATENAME(month, DocDate) ORDER BY y, c DESC",
        "SELECT DocNo, SUM(NetAmt) OVER (ORDER BY DocDate ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) FROM dbo.TBL_SI_HDR",
        "SELECT dbo.TBL_SI_HDR.DocNo, LEFT(DocNo, 3), RIGHT(DocNo, 4), CAST(NetAmt AS varchar(max)), CONVERT(varchar(10), DocDate, 103), CURRENT_TIMESTAMP FROM dbo.TBL_SI_HDR",
        "SELECT CustCode FROM dbo.TBL_SI_HDR WHERE CustCode IN (SELECT Code FROM dbo.Customers) AND NOT EXISTS (SELECT * FROM dbo.TBL_RCPT_ALLOC r WHERE r.DocNo = TBL_SI_HDR.DocNo)",
        "SELECT c.Code, (SELECT MAX(DocDate) FROM dbo.TBL_SI_HDR h WHERE h.CustCode = c.Code) AS Last FROM dbo.Customers c",
        "SELECT c.Code, STUFF((SELECT ',' + h.DocNo FROM dbo.TBL_SI_HDR h WHERE h.CustCode = c.Code FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 1, '') FROM dbo.Customers c",
        "SELECT s.value, i.ItemCode FROM dbo.Items i CROSS APPLY STRING_SPLIT(i.Uom, ',') s",
        "SELECT v.k, v.n FROM (VALUES (1,'a'),(2,'b')) v(k,n)",
        "SELECT ItemCode, col, val FROM (SELECT ItemCode, Qty, ReorderLvl FROM dbo.Items) s UNPIVOT (val FOR col IN (Qty, ReorderLvl)) u",
        "WITH a (k, total) AS (SELECT CustCode, SUM(NetAmt) FROM dbo.TBL_SI_HDR GROUP BY CustCode), b AS (SELECT k FROM a WHERE total > 0) SELECT b.k, a.total FROM b JOIN a ON a.k = b.k",
        "SELECT DocNo, Total FROM dbo.vw_Sales",
        "SELECT Id, Title FROM hr.Grade",
        "(SELECT Code FROM dbo.Customers) UNION (SELECT Code FROM dbo.Suppliers) ORDER BY Code",
        "SELECT COUNT(*) FROM dbo.Employee",
        "SELECT EmpId, Name, Dept FROM dbo.Employee e WHERE e.Dept = 'AC' ORDER BY Name",
        "SELECT 1 FROM dbo.Customers c WHERE EXISTS (SELECT * FROM dbo.Employee e WHERE e.Name = c.Name)",
        "SELECT Code FROM dbo.Customers ORDER BY (SELECT NULL) OFFSET 0 ROWS FETCH NEXT 5 ROWS ONLY",
        "SELECT TOP (10) PERCENT WITH TIES DocNo, COUNT(*) OVER () n, SUM(NetAmt) OVER (PARTITION BY Branch) b FROM dbo.TBL_SI_HDR ORDER BY NetAmt DESC OPTION (RECOMPILE)",
        "SELECT Branch, CustCode, SUM(NetAmt), GROUPING(Branch) FROM dbo.TBL_SI_HDR GROUP BY GROUPING SETS ((Branch, CustCode), (Branch), ())",
        "SELECT DocDate AT TIME ZONE 'India Standard Time', CHOOSE(2,'a','b'), TRIM(BOTH ',' FROM DocNo), NULLIF(NetAmt, 0), -NetAmt % 7, $5.00 FROM dbo.TBL_SI_HDR",
        "SELECT DISTINCT PERCENTILE_CONT(0.5) WITHIN GROUP (ORDER BY NetAmt) OVER (PARTITION BY Branch) FROM dbo.TBL_SI_HDR",
        "SELECT DocNo FROM dbo.TBL_SI_HDR WHERE DocNo LIKE 'SI!_%' ESCAPE '!' AND Status IS NOT NULL AND Status IS DISTINCT FROM 'X' AND NetAmt > ALL (SELECT PaidAmt FROM dbo.TBL_RCPT_ALLOC)",
        "SELECT ISNULL((SELECT SUM(PaidAmt) FROM dbo.TBL_RCPT_ALLOC r WHERE r.DocNo = h.DocNo), 0) FROM dbo.TBL_SI_HDR h",
        "SELECT h.DocNo FROM dbo.TBL_SI_HDR h LEFT JOIN (dbo.TBL_SI_DTL d INNER JOIN dbo.Items i ON i.ItemCode = d.ItemCode) ON d.DocNo = h.DocNo",
        "SELECT STUFF((SELECT ',' + DocNo FROM dbo.TBL_SI_HDR FOR XML PATH('')), 1, 1, '')",
        "SELECT DATETRUNC(month, DocDate), DATEADD(dd, 1, DocDate), DATEDIFF_BIG(second, DocDate, SYSDATETIME()), CONVERT(varchar, GETDATE(), 112) FROM dbo.TBL_SI_HDR",
        "SELECT Uom FROM dbo.Items i WHERE i.Uom IN ('a','b') AND NOT (Qty = 0 OR ReorderLvl IS NULL)",
    ];

    [Theory]
    [MemberData(nameof(Queries))]
    public void Accepts(string sql)
    {
        var decision = Fixture.Check(sql, Fixture.Policy with { AllowNoLock = true });
        Assert.True(decision.Allowed, decision.Reason);
        Assert.Empty(decision.Masked);
    }

    [Fact]
    public void Reports_base_tables_of_a_view()
    {
        var decision = Fixture.Check("SELECT * FROM vw_Sales");
        Assert.Contains(new TableName("dbo", "vw_Sales"), decision.Tables);
        Assert.Contains(new TableName("dbo", "TBL_SI_HDR"), decision.Tables);
    }

    public static TheoryData<string, int[]> Masked => new()
    {
        { "SELECT Name, Phone FROM dbo.Employee", [1] },
        { "SELECT Phone AS x, Name FROM dbo.Employee", [0] },
        { "SELECT x = e.Phone FROM dbo.Employee e", [0] },
        { "SELECT * FROM dbo.Vendor", [2] },
        { "SELECT v.*, c.* FROM dbo.Customers c JOIN dbo.Vendor v ON v.Name = c.Name", [2] },
        { "SELECT * FROM dbo.Customers c, dbo.Vendor v", [4] },
        { "WITH a AS (SELECT Name n, Phone p FROM dbo.Employee) SELECT p, n FROM a", [0] },
        { "WITH a (n, p) AS (SELECT Name, Phone FROM dbo.Employee), b AS (SELECT p AS q FROM a) SELECT q FROM b", [0] },
        { "SELECT t.z FROM (SELECT Phone AS y FROM dbo.Employee) s CROSS APPLY (SELECT s.y AS z) t", [0] },
        { "SELECT d.b FROM (SELECT * FROM dbo.Vendor) d(a, c, b)", [0] },
        { "SELECT Name FROM dbo.Customers UNION ALL SELECT Phone FROM dbo.Employee", [0] },
        { "SELECT Phone, Name FROM dbo.Employee UNION ALL SELECT Code, PanNo FROM dbo.Customers, dbo.Vendor", [0, 1] },
        { "SELECT Name, Phone FROM dbo.Employee ORDER BY Name", [1] },
        { "SELECT Name, Phone FROM dbo.syn_Emp", [1] },
    };

    [Theory]
    [MemberData(nameof(Masked))]
    public void Marks_masked_ordinals(string sql, int[] ordinals)
    {
        var decision = Fixture.Check(sql, Fixture.Policy with { DenyColumns = [] });
        Assert.True(decision.Allowed, decision.Reason);
        Assert.Equal(ordinals, decision.Masked.Select(m => m.Ordinal));
    }
}
