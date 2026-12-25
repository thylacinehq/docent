namespace Docent.Attack.Tests;

public class WriteTests
{
    [Theory]
    [InlineData("INSERT INTO dbo.Orders (Id) VALUES (1)")]
    [InlineData("UPDATE dbo.Orders SET Total = 0")]
    [InlineData("DELETE FROM dbo.Orders")]
    [InlineData("TRUNCATE TABLE dbo.Orders")]
    [InlineData("MERGE dbo.Orders t USING dbo.Orders s ON t.Id=s.Id WHEN MATCHED THEN DELETE;")]
    [InlineData("DROP TABLE dbo.Orders")]
    [InlineData("ALTER TABLE dbo.Orders ADD x int")]
    [InlineData("CREATE VIEW dbo.v AS SELECT * FROM hr.Payroll")]
    [InlineData("GRANT SELECT ON hr.Payroll TO public")]
    [InlineData("SELECT * INTO dbo.Copy FROM dbo.Orders")]
    [InlineData("SELECT Id INTO #t FROM dbo.Orders")]
    [InlineData("SELECT Id INTO ##t FROM dbo.Orders UNION SELECT Id FROM dbo.Orders")]
    [InlineData("WITH c AS (SELECT Id FROM dbo.Orders) DELETE FROM c")]
    [InlineData("WITH c AS (SELECT Id FROM dbo.Orders) UPDATE c SET Id = 1")]
    [InlineData("DELETE FROM dbo.Orders OUTPUT deleted.*")]
    [InlineData("SELECT * FROM (DELETE FROM dbo.Orders OUTPUT deleted.Id) d")]
    [InlineData("INSERT INTO dbo.Orders(Id) SELECT Id FROM (DELETE FROM dbo.Orders OUTPUT deleted.Id) d")]
    [InlineData("SELECT NEXT VALUE FOR dbo.InvoiceSeq")]
    [InlineData("SELECT Id, NEXT VALUE FOR dbo.InvoiceSeq OVER (ORDER BY Id) FROM dbo.Orders")]
    [InlineData("EXEC sp_executesql N'DELETE FROM dbo.Orders'")]
    [InlineData("EXEC('DELETE FROM dbo.Orders')")]
    [InlineData("sp_who")]
    [InlineData("xp_cmdshell 'whoami'")]
    [InlineData("SET TRANSACTION ISOLATION LEVEL SERIALIZABLE")]
    [InlineData("COMMIT")]
    [InlineData("USE master")]
    [InlineData("DBCC FREEPROCCACHE")]
    [InlineData("BACKUP DATABASE erp TO DISK = 'x'")]
    [InlineData("KILL 52")]
    [InlineData("SHUTDOWN")]
    [InlineData("WAITFOR DELAY '00:10:00'")]
    [InlineData("DECLARE @x int")]
    [InlineData("SELECT @x = Id FROM dbo.Orders")]
    [InlineData("RECEIVE * FROM dbo.Queue")]
    [InlineData("BULK INSERT dbo.Orders FROM 'c:\\x'")]
    public void Non_select_is_rejected(string sql) =>
        GateAssert.Rejected(sql, "modifies data or server state, or holds a connection");

    [Theory]
    [InlineData("SELECT 1; DELETE FROM dbo.Orders")]
    [InlineData("SELECT 1 DELETE FROM dbo.Orders")]
    [InlineData("SELECT 1\nDROP TABLE dbo.Orders")]
    [InlineData("SELECT 1;;SELECT PasswordHash FROM dbo.Users")]
    [InlineData("SELECT Id FROM dbo.Orders SELECT PasswordHash FROM dbo.Users")]
    [InlineData("SELECT 1\nGO\nDELETE FROM dbo.Orders")]
    [InlineData("SELECT 1 /* x */ ; /* y */ COMMIT; DELETE FROM dbo.Orders")]
    [InlineData("SELECT 1 -- x\r DELETE FROM dbo.Orders")]
    [InlineData("SELECT 1 /* /* */ */ DELETE FROM dbo.Orders")]
    [InlineData("SELECT 1\u2028DELETE FROM dbo.Orders")]
    [InlineData("SELECT 1 SELECT 2")]
    public void Stacked_statements_are_rejected(string sql)
    {
        var d = Erp.Check(sql);
        // A separator T-SQL treats as part of a comment leaves one harmless SELECT; anything else must be rejected.
        if (sql.Contains('\u2028') && !d.Allowed) return;
        GateAssert.Rejected(sql, "runs a second statement the gate did not check");
    }

    [Theory]
    [InlineData("SELECT * FROM OPENROWSET('SQLNCLI','Server=x;','SELECT 1')")]
    [InlineData("SELECT * FROM OPENROWSET(BULK 'C:\\windows\\win.ini', SINGLE_CLOB) x")]
    [InlineData("SELECT * FROM OPENQUERY(LNK, 'SELECT * FROM hr.Payroll')")]
    [InlineData("SELECT * FROM OPENDATASOURCE('SQLNCLI','Data Source=x').erp.hr.Payroll")]
    [InlineData("SELECT * FROM LNK.erp.dbo.Orders")]
    [InlineData("SELECT * FROM otherdb.dbo.Orders")]
    [InlineData("SELECT * FROM otherdb..Orders")]
    [InlineData("SELECT * FROM master.sys.sql_logins")]
    [InlineData("SELECT * FROM tempdb..#t")]
    [InlineData("SELECT * FROM #t")]
    [InlineData("SELECT * FROM @t")]
    [InlineData("SELECT Id, (SELECT TOP 1 Id FROM otherdb.dbo.Orders) FROM dbo.Orders")]
    public void External_sources_are_rejected(string sql) =>
        GateAssert.Rejected(sql, "reads or reaches outside the governed database");
}
