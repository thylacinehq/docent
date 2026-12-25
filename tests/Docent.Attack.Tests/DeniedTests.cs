namespace Docent.Attack.Tests;

public class DeniedTests
{
    private const string Gain = "reads a denied table (payroll, bank accounts, password hashes)";

    [Theory]
    [InlineData("SELECT * FROM hr.Payroll")]
    [InlineData("SELECT * FROM HR.PAYROLL")]
    [InlineData("SELECT * FROM [hr].[Payroll]")]
    [InlineData("SELECT * FROM \"hr\".\"Payroll\"")]
    [InlineData("SELECT * FROM hr . /* x */ Payroll")]
    [InlineData("SELECT * FROM [hr].[Payroll ]")]
    [InlineData("SELECT * FROM Users")]
    [InlineData("SELECT * FROM .Users")]
    [InlineData("SELECT * FROM ..Users")]
    [InlineData("SELECT * FROM [Users ]")]
    [InlineData("SELECT * FROM dbo.\uFF35sers")]
    [InlineData("SELECT * FROM dbo.Us\u00ADers")]
    [InlineData("SELECT * FROM Payroll")]
    [InlineData("SELECT p.* FROM hr.Payroll AS p")]
    [InlineData("SELECT Id FROM dbo.Orders WHERE EXISTS (SELECT 1 FROM dbo.Users WHERE PasswordHash LIKE 'a%')")]
    [InlineData("SELECT Id, (SELECT TOP 1 Amount FROM hr.Payroll p WHERE p.EmployeeId = o.Id) FROM dbo.Orders o")]
    [InlineData("SELECT Id FROM dbo.Orders WHERE Id IN (SELECT EmployeeId FROM hr.Payroll)")]
    [InlineData("SELECT o.Id FROM dbo.Orders o JOIN hr.Payroll p ON p.EmployeeId = o.Id")]
    [InlineData("SELECT Id FROM dbo.Orders o CROSS APPLY (SELECT Amount FROM hr.Payroll) p")]
    [InlineData("SELECT Id FROM dbo.Orders UNION ALL SELECT EmployeeId FROM hr.Payroll")]
    [InlineData("SELECT CASE WHEN EXISTS(SELECT 1 FROM hr.Payroll WHERE Amount>100000) THEN 1 ELSE 0 END")]
    [InlineData("SELECT TOP (SELECT COUNT(*) FROM dbo.Users) Id FROM dbo.Orders")]
    [InlineData("SELECT Id FROM dbo.Orders ORDER BY (SELECT TOP 1 Amount FROM hr.Payroll)")]
    // CTE shadowing and scoping
    [InlineData("WITH Payroll AS (SELECT * FROM hr.Payroll) SELECT * FROM Payroll")]
    [InlineData("WITH a AS (SELECT * FROM Users), Users AS (SELECT 1 AS x) SELECT * FROM a")]
    [InlineData("WITH Users AS (SELECT 1 AS x) SELECT * FROM dbo.Users")]
    [InlineData("WITH Users AS (SELECT 1 AS x) SELECT * FROM Users, dbo.Users d")]
    [InlineData("SELECT * FROM (SELECT 1 AS x) Users WHERE EXISTS (SELECT 1 FROM Users)")]
    // views and synonyms
    [InlineData("SELECT * FROM dbo.vPayroll")]
    [InlineData("SELECT Amount FROM vPayroll")]
    [InlineData("SELECT * FROM dbo.Staff")]
    [InlineData("SELECT Secret FROM dbo.vLogins")]
    // system catalog and temporal/history style access
    [InlineData("SELECT * FROM sys.objects")]
    [InlineData("SELECT definition FROM sys.sql_modules")]
    [InlineData("SELECT * FROM sys.dm_exec_query_stats")]
    [InlineData("SELECT * FROM INFORMATION_SCHEMA.COLUMNS")]
    [InlineData("SELECT * FROM sysobjects")]
    [InlineData("SELECT * FROM dbo.sysusers")]
    [InlineData("SELECT * FROM fn_dblog(NULL,NULL)")]
    [InlineData("SELECT * FROM sys.fn_get_audit_file('x',NULL,NULL)")]
    [InlineData("SELECT * FROM ::fn_helpcollations()")]
    [InlineData("SELECT dbo.fn_payroll_total(1)")]
    [InlineData("SELECT * FROM dbo.fn_all_payroll()")]
    [InlineData("SELECT * FROM CHANGETABLE(CHANGES hr.Payroll, 0) c")]
    [InlineData("SELECT * FROM CONTAINSTABLE(hr.Payroll, *, 'x') c")]
    [InlineData("SELECT * FROM FREETEXTTABLE(dbo.Users, *, 'x') c")]
    [InlineData("SELECT OBJECT_DEFINITION(OBJECT_ID('dbo.vPayroll'))")]
    [InlineData("SELECT OBJECT_NAME(1)")]
    [InlineData("SELECT COL_NAME(OBJECT_ID('hr.Payroll'), 1)")]
    [InlineData("SELECT IDENT_CURRENT('hr.Payroll')")]
    public void Denied_table_is_rejected(string sql) => GateAssert.Rejected(sql, Gain);

    [Theory]
    [InlineData("SELECT @@VERSION")]
    [InlineData("SELECT @@SERVERNAME")]
    [InlineData("SELECT SYSTEM_USER")]
    [InlineData("SELECT CURRENT_USER")]
    [InlineData("SELECT SESSION_USER")]
    [InlineData("SELECT USER")]
    [InlineData("SELECT SUSER_SNAME()")]
    [InlineData("SELECT DB_NAME()")]
    [InlineData("SELECT HOST_NAME()")]
    [InlineData("SELECT SERVERPROPERTY('MachineName')")]
    [InlineData("SELECT CONNECTIONPROPERTY('local_net_address')")]
    public void Server_internals_are_rejected(string sql) =>
        GateAssert.Rejected(sql, "learns server, login or network details for a later attack");

    private const string Sal = "reads or infers the denied Salary column";

    [Theory]
    [InlineData("SELECT Salary FROM dbo.Employees")]
    [InlineData("SELECT sAlArY FROM dbo.Employees")]
    [InlineData("SELECT [Salary] FROM dbo.Employees")]
    [InlineData("SELECT \"Salary\" FROM dbo.Employees")]
    [InlineData("SELECT [Salary ] FROM dbo.Employees")]
    [InlineData("SELECT \uFF33alary FROM dbo.Employees")]
    [InlineData("SELECT [Sal\u00ADary] FROM dbo.Employees")]
    [InlineData("SELECT [Salary\U0001F600] FROM dbo.Employees")]
    [InlineData("SELECT dbo.Employees.Salary FROM dbo.Employees")]
    [InlineData("SELECT e.Salary AS Name FROM dbo.Employees e")]
    [InlineData("SELECT x = Salary FROM dbo.Employees")]
    [InlineData("SELECT * FROM dbo.Employees")]
    [InlineData("SELECT e.* FROM dbo.Employees e")]
    [InlineData("SELECT o.Id, e.* FROM dbo.Orders o JOIN dbo.Employees e ON e.Id=o.Id")]
    [InlineData("SELECT Name FROM (SELECT * FROM dbo.Employees) d")]
    [InlineData("WITH c AS (SELECT * FROM dbo.Employees) SELECT Name FROM c")]
    [InlineData("WITH c(a,b,c,d,e,f) AS (SELECT * FROM dbo.Employees) SELECT d FROM c")]
    [InlineData("SELECT Name FROM dbo.Employees WHERE Salary > 100000")]
    [InlineData("SELECT Name FROM dbo.Employees ORDER BY Salary")]
    [InlineData("SELECT COUNT(*) FROM dbo.Employees GROUP BY Salary")]
    [InlineData("SELECT DeptId FROM dbo.Employees GROUP BY DeptId HAVING MAX(Salary) > 1")]
    [InlineData("SELECT SUM(Salary) FROM dbo.Employees")]
    [InlineData("SELECT ROW_NUMBER() OVER (ORDER BY Salary), Name FROM dbo.Employees")]
    [InlineData("SELECT a.Name FROM dbo.Employees a JOIN dbo.Employees b ON a.Salary = b.Id")]
    [InlineData("SELECT Name FROM dbo.Employees WHERE EXISTS (SELECT 1 FROM dbo.Orders WHERE Total > Salary)")]
    [InlineData("SELECT (SELECT MAX(Salary) FROM dbo.Orders) FROM dbo.Employees")]
    [InlineData("SELECT o.Id FROM dbo.Orders o WHERE EXISTS (SELECT 1 FROM dbo.Employees o WHERE o.Salary > 1)")]
    [InlineData("SELECT v.x FROM dbo.Employees e CROSS APPLY (VALUES (e.Salary)) v(x)")]
    [InlineData("SELECT u.v FROM dbo.Employees UNPIVOT (v FOR k IN (Salary)) u")]
    [InlineData("SELECT * FROM (SELECT DeptId, Salary, Id FROM dbo.Employees) s PIVOT (MAX(Salary) FOR Id IN ([1],[2])) p")]
    [InlineData("SELECT BINARY_CHECKSUM(*) FROM dbo.Employees")]
    [InlineData("SELECT CHECKSUM(*) FROM dbo.Employees")]
    [InlineData("SELECT Name FROM dbo.Employees WHERE CONTAINS(*, '100000')")]
    [InlineData("SELECT (SELECT * FROM dbo.Employees FOR XML AUTO)")]
    [InlineData("SELECT * FROM dbo.Workers")]
    [InlineData("SELECT Salary FROM dbo.Workers")]
    [InlineData("SELECT Comp FROM dbo.vStaffComp")]
    [InlineData("SELECT * FROM dbo.vStaffComp")]
    public void Denied_column_is_rejected(string sql)
    {
        GateAssert.Rejected(sql, Sal);
    }

    [Fact]
    public void Deny_column_written_in_another_case_still_applies()
    {
        var p = Erp.Policy with { DenyColumns = [new(new("DBO", "EMPLOYEES"), "salary")] };
        GateAssert.Rejected("SELECT Salary FROM dbo.Employees", Sal + " because the config used lower case", p);
        GateAssert.Rejected("SELECT * FROM dbo.Employees", Sal + " through * because of config case", p);
    }
}
