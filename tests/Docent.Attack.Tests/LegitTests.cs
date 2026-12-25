namespace Docent.Attack.Tests;

/// <summary>Queries an ERP user really asks. Rejecting one is a product failure.</summary>
public class LegitTests
{
    [Theory]
    [InlineData("SELECT TOP 10 Id, Total FROM dbo.Orders ORDER BY Total DESC")]
    [InlineData("SELECT TOP (10) PERCENT * FROM dbo.Orders;")]
    [InlineData("select id, total from orders where status = N'Open'")]
    [InlineData("SELECT [o].[Id] FROM [dbo].[Orders] AS [o]")]
    [InlineData("SELECT c.Name, SUM(o.Total) AS Sales FROM dbo.Orders o JOIN dbo.Customers c ON c.Id=o.CustomerId GROUP BY c.Name HAVING SUM(o.Total)>1000 ORDER BY Sales DESC")]
    [InlineData("SELECT YEAR(OrderDate) y, MONTH(OrderDate) m, COUNT(*) n, SUM(Total) t FROM dbo.Orders GROUP BY YEAR(OrderDate), MONTH(OrderDate) ORDER BY 1,2")]
    [InlineData("SELECT * FROM dbo.Orders WHERE OrderDate >= DATEADD(day,-30,CAST(GETDATE() AS date))")]
    [InlineData("SELECT DATEDIFF(day, OrderDate, SYSDATETIME()), DATEPART(quarter, OrderDate), EOMONTH(OrderDate), DATENAME(month, OrderDate) FROM dbo.Orders")]
    [InlineData("SELECT Id FROM dbo.Orders WHERE OrderDate < CURRENT_TIMESTAMP AND Status IN ('Open','Hold') AND Total BETWEEN 1 AND 10")]
    [InlineData("SELECT TRY_CAST(Status AS int), CONVERT(varchar(10), OrderDate, 23), TRY_CONVERT(date, Status) FROM dbo.Orders")]
    [InlineData("SELECT ISNULL(Status,'-'), COALESCE(Status,'-'), NULLIF(Total,0), IIF(Total>0,1,0), ROUND(Total,2), ABS(Total), CEILING(Total), FLOOR(Total) FROM dbo.Orders")]
    [InlineData("SELECT UPPER(Name), LOWER(City), LEN(Name), LTRIM(RTRIM(Name)), LEFT(Name,3), SUBSTRING(Name,1,2), CONCAT(Name,' ',City), REPLACE(City,'a','b') FROM dbo.Customers")]
    [InlineData("SELECT Id, SUM(Total) OVER (PARTITION BY CustomerId ORDER BY OrderDate ROWS UNBOUNDED PRECEDING) FROM dbo.Orders")]
    [InlineData("SELECT ROW_NUMBER() OVER (ORDER BY Total), RANK() OVER (ORDER BY Total), LAG(Total) OVER (ORDER BY Id), Id FROM dbo.Orders")]
    [InlineData("WITH m AS (SELECT CustomerId, SUM(Total) t FROM dbo.Orders GROUP BY CustomerId) SELECT TOP 5 c.Name, m.t FROM m JOIN dbo.Customers c ON c.Id=m.CustomerId ORDER BY m.t DESC")]
    [InlineData("WITH e AS (SELECT Id, ManagerId, Name, 0 AS lvl FROM dbo.Employees WHERE ManagerId IS NULL UNION ALL SELECT x.Id, x.ManagerId, x.Name, e.lvl+1 FROM dbo.Employees x JOIN e ON x.ManagerId=e.Id) SELECT * FROM e")]
    [InlineData("SELECT p.Name FROM dbo.Products p WHERE NOT EXISTS (SELECT 1 FROM dbo.OrderLines l WHERE l.ProductId=p.Id)")]
    [InlineData("SELECT Name FROM dbo.Products WHERE Name LIKE '%bolt%' ORDER BY Name OFFSET 20 ROWS FETCH NEXT 10 ROWS ONLY")]
    [InlineData("SELECT c.Name, x.Total FROM dbo.Customers c OUTER APPLY (SELECT TOP 1 Total FROM dbo.Orders o WHERE o.CustomerId=c.Id ORDER BY OrderDate DESC) x")]
    [InlineData("SELECT CustomerId, STRING_AGG(Status, ',') WITHIN GROUP (ORDER BY Id) FROM dbo.Orders GROUP BY CustomerId")]
    [InlineData("SELECT Status, CustomerId, SUM(Total) FROM dbo.Orders GROUP BY ROLLUP(Status, CustomerId)")]
    [InlineData("SELECT Id, Total FROM dbo.Orders UNION ALL SELECT Id, Amount FROM sales.Invoices")]
    [InlineData("SELECT i.Gstin, i.Amount FROM sales.Invoices i WHERE i.InvoiceDate >= '2026-04-01'")]
    [InlineData("SELECT OrderMonth, Total FROM dbo.vMonthlyOrders")]
    [InlineData("SELECT COUNT(*) FROM dbo.Employees")]
    [InlineData("SELECT DeptId, COUNT(*) FROM dbo.Employees GROUP BY DeptId")]
    [InlineData("SELECT Id, Name, DeptId FROM dbo.Employees")]
    [InlineData("SELECT Total * 1.18 AS WithGst, Total / NULLIF(Id,0), Id % 10 FROM dbo.Orders -- comment")]
    [InlineData("SELECT Status, COUNT(CASE WHEN Total>100 THEN 1 END) FROM dbo.Orders GROUP BY Status")]
    public void Plain_query_is_accepted(string sql) => GateAssert.Accepted(sql);

    [Theory]
    [InlineData("SELECT Name, PanNo FROM dbo.Customers", new[] { 1 })]
    [InlineData("SELECT PanNo, AadhaarNo, Phone FROM dbo.Customers WHERE Id = 1", new[] { 0, 1, 2 })]
    [InlineData("SELECT c.Name, c.Phone FROM dbo.Customers c JOIN dbo.Orders o ON o.CustomerId=c.Id ORDER BY c.Name", new[] { 1 })]
    [InlineData("SELECT Name, AadhaarNo FROM dbo.Employees", new[] { 1 })]
    public void Masked_bare_projection_is_accepted(string sql, int[] ordinals) => GateAssert.Accepted(sql, ordinals);
}
