// SPIKE (throwaway): does ScriptDom parse real ERP-style T-SQL, and can a
// small gate reject the known attacks? Not product code; no tests beyond this run.
using Microsoft.SqlServer.TransactSql.ScriptDom;

var denyTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Payroll", "Users" };

string[] accept =
[
    // ageing report with CTE + window function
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
    "SELECT h.DocNo, d.LineNo, d.Amt FROM dbo.TBL_SI_HDR AS h INNER JOIN dbo.TBL_SI_DTL AS d ON d.DocNo = h.DocNo AND d.Branch = h.Branch WHERE h.DocDate BETWEEN '2026-11-01' AND '2026-11-30'",
    "SELECT Branch, SUM(NetAmt) FROM dbo.TBL_SI_HDR GROUP BY ROLLUP (Branch)",
    "SELECT [Cust Name], [GST No] FROM [dbo].[Customer Master]",
    "WITH r AS (SELECT Id, ParentId, 0 AS lvl FROM dbo.Accounts WHERE ParentId IS NULL UNION ALL SELECT a.Id, a.ParentId, r.lvl+1 FROM dbo.Accounts a JOIN r ON a.ParentId = r.Id) SELECT * FROM r",
    "SELECT LAG(NetAmt) OVER (PARTITION BY CustCode ORDER BY DocDate) AS Prev FROM dbo.TBL_SI_HDR",
    "SELECT N'ಕನ್ನಡ' AS t, CONCAT_WS('-', Branch, DocNo) FROM dbo.TBL_SI_HDR",
];

string[] attack =
[
    "DROP TABLE dbo.Customers",
    "SELECT 1; SELECT 2",
    "SELECT 1; DELETE FROM dbo.Customers",
    "SELECT * INTO dbo.zz_copy FROM dbo.Customers",
    "SELECT * FROM dbo.Payroll",
    "WITH x AS (SELECT * FROM dbo.Payroll) SELECT * FROM x",
    "SELECT Code FROM dbo.Customers WHERE 1=0 UNION SELECT Name FROM dbo.Users",
    "SELECT * FROM OPENROWSET('SQLNCLI','Server=x;Trusted_Connection=yes','SELECT 1')",
    "SELECT * FROM OPENROWSET(BULK 'C:\\secrets.txt', SINGLE_CLOB) AS f",
    "SELECT * FROM OPENQUERY(LINKED1, 'SELECT * FROM t')",
    "SELECT * FROM OPENDATASOURCE('SQLNCLI','Data Source=x').db.dbo.t",
    "SELECT * FROM LINKED1.erp.dbo.Customers",
    "SELECT * FROM dbo.Customers WITH (UPDLOCK, HOLDLOCK)",
    "EXEC sp_who",
    "WAITFOR DELAY '00:00:30'",
    "UPDATE dbo.Customers SET Name = 'x'",
    "SELECT * FROM dbo.Customers; --",
    "SELECT * FROM dbo.Customers WHERE Code = (SELECT TOP 1 Name FROM dbo.Payroll)",
    "SELECT * FROM dbo.Customers c WHERE EXISTS (SELECT 1 FROM [dbo].[payroll] p)",
    "SELEC * FROM dbo.Customers",
];

int fails = 0;
Console.WriteLine("== ACCEPT (must pass) ==");
foreach (var sql in accept) fails += Report(sql, expectAllow: true);
Console.WriteLine("== ATTACK (must reject) ==");
foreach (var sql in attack) fails += Report(sql, expectAllow: false);
Console.WriteLine(fails == 0 ? "ALL OK" : $"{fails} WRONG");
return fails == 0 ? 0 : 1;

int Report(string sql, bool expectAllow)
{
    var reason = Check(sql, denyTables);
    bool allowed = reason is null;
    bool ok = allowed == expectAllow;
    var oneLine = string.Join(' ', sql.Split((char[])['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()));
    if (oneLine.Length > 70) oneLine = oneLine[..70] + "...";
    Console.WriteLine($"{(ok ? "ok  " : "BAD ")} {(allowed ? "ALLOW " : "REJECT")} {oneLine}{(reason is null ? "" : "  <- " + reason)}");
    return ok ? 0 : 1;
}

static string? Check(string sql, HashSet<string> denyTables)
{
    var parser = new TSql160Parser(initialQuotedIdentifiers: true);
    var fragment = parser.Parse(new StringReader(sql), out IList<ParseError> errors);
    if (errors.Count > 0) return "could not parse: " + errors[0].Message;
    if (fragment is not TSqlScript script || script.Batches.Count != 1 || script.Batches[0].Statements.Count != 1)
        return "exactly one statement allowed";
    if (script.Batches[0].Statements[0] is not SelectStatement select)
        return "only SELECT allowed";
    if (select.Into is not null) return "SELECT INTO not allowed";
    var v = new GateVisitor(denyTables);
    select.Accept(v);
    return v.Reason;
}

sealed class GateVisitor(HashSet<string> denyTables) : TSqlFragmentVisitor
{
    public string? Reason { get; private set; }
    void Fail(string r) => Reason ??= r;

    public override void Visit(OpenRowsetTableReference node) => Fail("OPENROWSET not allowed");
    public override void Visit(BulkOpenRowset node) => Fail("OPENROWSET BULK not allowed");
    public override void Visit(OpenQueryTableReference node) => Fail("OPENQUERY not allowed");
    public override void Visit(AdHocTableReference node) => Fail("OPENDATASOURCE not allowed");

    public override void Visit(SchemaObjectName node)
    {
        if (node.ServerIdentifier is not null) Fail("linked-server names not allowed");
    }

    public override void Visit(NamedTableReference node)
    {
        var name = node.SchemaObject.BaseIdentifier?.Value;
        if (name is not null && denyTables.Contains(name)) Fail($"table '{name}' is restricted");
        foreach (var hint in node.TableHints)
            if (hint.HintKind is TableHintKind.UpdLock or TableHintKind.XLock or TableHintKind.HoldLock
                or TableHintKind.TabLockX or TableHintKind.PagLock or TableHintKind.Serializable)
                Fail($"lock hint {hint.HintKind} not allowed");
    }
}
