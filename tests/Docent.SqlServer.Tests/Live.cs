using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace Docent.SqlServer.Tests;

internal static class Live
{
    public const string Variable = "DOCENT_TEST_SA";
    public static string? Sa => Environment.GetEnvironmentVariable(Variable);
    public const string SkipReason = "SKIPPED, NOT PASSED: set DOCENT_TEST_SA to a sysadmin connection string.";
}

public sealed class LiveFactAttribute : FactAttribute
{
    public LiveFactAttribute()
    {
        if (string.IsNullOrEmpty(Live.Sa)) Skip = Live.SkipReason;
    }
}

public sealed class LiveTheoryAttribute : TheoryAttribute
{
    public LiveTheoryAttribute()
    {
        if (string.IsNullOrEmpty(Live.Sa)) Skip = Live.SkipReason;
    }
}

/// <summary>A small fake ERP, a second database, and a login made by the real least-privilege script.</summary>
public sealed class ErpDatabase : IAsyncLifetime
{
    private readonly string _id = Guid.NewGuid().ToString("N")[..8];
    private const string Password = "Rd_Only_Pa55!x";

    public string Database => "docent_erp_" + _id;
    public string Other => "docent_other_" + _id;
    public string Login => "docent_reader_" + _id;

    public string SaConnection { get; private set; } = "";
    public string ReaderConnection { get; private set; } = "";

    public async Task InitializeAsync()
    {
        if (string.IsNullOrEmpty(Live.Sa)) return;

        await WaitForServer();
        await Server($"CREATE DATABASE [{Database}]");
        await Server($"CREATE DATABASE [{Other}]");
        await Server($"USE [{Other}]; CREATE TABLE dbo.Elsewhere (Id int)");
        SaConnection = new SqlConnectionStringBuilder(Live.Sa) { InitialCatalog = Database }.ConnectionString;

        foreach (var batch in Schema.Replace("{OTHER}", Other).Split("\nGO\n")) await Sa(batch);

        var script = LeastPrivilegeScript.For(Database, Login, ["dbo"]).Replace("CHANGE_ME", Password)
            .Replace("\r\n", "\n");
        await using var connection = new SqlConnection(Live.Sa);
        await connection.OpenAsync();
        foreach (var batch in Regex.Split(script, @"^GO$", RegexOptions.Multiline))
        {
            if (string.IsNullOrWhiteSpace(batch)) continue;
            await using var command = new SqlCommand(batch, connection);
            await command.ExecuteNonQueryAsync();
        }

        ReaderConnection = new SqlConnectionStringBuilder(Live.Sa)
        {
            InitialCatalog = Database,
            UserID = Login,
            Password = Password,
        }.ConnectionString;
    }

    public async Task DisposeAsync()
    {
        if (string.IsNullOrEmpty(Live.Sa) || SaConnection == "") return;
        SqlConnection.ClearAllPools();
        await Server($"ALTER DATABASE [{Database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{Database}]");
        await Server($"ALTER DATABASE [{Other}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{Other}]");
        await Server($"DROP LOGIN [{Login}]");
    }

    public Task Sa(string sql) => Execute(SaConnection, sql);
    public Task Server(string sql) => Execute(Live.Sa!, sql);

    public async Task<object?> Scalar(string sql)
    {
        await using var connection = new SqlConnection(SaConnection);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        return await command.ExecuteScalarAsync();
    }

    private static async Task Execute(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
        await command.ExecuteNonQueryAsync();
    }

    // A freshly started container refuses logins for a while.
    private static async Task WaitForServer()
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await Execute(Live.Sa!, "SELECT 1");
                return;
            }
            catch (SqlException) when (attempt < 60)
            {
                await Task.Delay(2000);
            }
        }
    }

    // All names and values are invented.
    private const string Schema = """
        CREATE TABLE dbo.EMPMST01 (EMPNO int PRIMARY KEY, EMPNM nvarchar(60), PANNO varchar(10), BASSAL decimal(12,2));
        CREATE TABLE dbo.SALHDR (DOCNO int PRIMARY KEY, EMPNO int, NETAMT decimal(12,2), REMARK nvarchar(100));
        INSERT dbo.EMPMST01 VALUES (1, N'Test Person One', 'ABCDE1234F', 1000), (2, N'Test Person Two', 'CANARY999Z', 2000);
        INSERT dbo.SALHDR VALUES (10, 1, 900, N'ok'), (11, 2, 1800, N'ok');
        GO
        CREATE SCHEMA hidden;
        GO
        CREATE TABLE hidden.BANKDTL (EMPNO int, ACNO varchar(20));
        GO
        CREATE VIEW dbo.VW_EMP AS SELECT EMPNO, EMPNM, PANNO FROM dbo.EMPMST01;
        GO
        CREATE VIEW dbo.VW_PAY AS SELECT e.EMPNM, s.NETAMT FROM dbo.VW_EMP e JOIN dbo.SALHDR s ON s.EMPNO = e.EMPNO;
        GO
        CREATE SYNONYM dbo.SYN_EMP FOR dbo.EMPMST01;
        CREATE SYNONYM dbo.SYN_PAY FOR dbo.VW_PAY;
        GO
        CREATE VIEW dbo.VW_VIASYN AS SELECT EMPNM FROM dbo.SYN_EMP;
        GO
        CREATE VIEW dbo.VW_CHAIN AS SELECT ACNO FROM hidden.BANKDTL;
        GO
        CREATE VIEW dbo.VW_STAR AS SELECT * FROM dbo.SALHDR;
        GO
        CREATE FUNCTION dbo.FN_UPPER (@v nvarchar(60)) RETURNS nvarchar(60) AS BEGIN RETURN UPPER(@v) END;
        GO
        CREATE VIEW dbo.VW_PUREFN AS SELECT dbo.FN_UPPER(EMPNM) AS NM FROM dbo.EMPMST01;
        GO
        CREATE FUNCTION dbo.FN_PAN (@e int) RETURNS varchar(10) AS
        BEGIN RETURN (SELECT PANNO FROM dbo.EMPMST01 WHERE EMPNO = @e) END;
        GO
        CREATE FUNCTION dbo.TF_PAN () RETURNS TABLE AS RETURN SELECT PANNO FROM dbo.EMPMST01;
        GO
        CREATE VIEW dbo.VW_FNREAD AS SELECT DOCNO, dbo.FN_PAN(EMPNO) AS P FROM dbo.SALHDR;
        GO
        CREATE VIEW dbo.VW_TVF AS SELECT PANNO FROM dbo.TF_PAN();
        GO
        CREATE TABLE dbo.CALC (EMPNO int, P AS dbo.FN_PAN(EMPNO));
        GO
        CREATE VIEW dbo.VW_XDB AS SELECT Id FROM [{OTHER}].dbo.Elsewhere;
        GO
        CREATE SYNONYM dbo.SYN_XDB FOR [{OTHER}].dbo.Elsewhere;
        CREATE SYNONYM dbo.SYN_LINKED FOR REMOTESRV.somedb.dbo.sometable;
        CREATE SYNONYM dbo.SYN_MISSING FOR dbo.NOSUCHTABLE;
        GO
        CREATE VIEW dbo.VW_OVERXDB AS SELECT Id FROM dbo.SYN_XDB;
        GO
        CREATE VIEW dbo.VW_SECRET WITH ENCRYPTION AS SELECT EMPNO FROM dbo.EMPMST01;
        GO
        CREATE VIEW dbo.VW_REMOTEWORD AS SELECT EMPNO FROM dbo.EMPMST01 /* OPENQUERY */;
        GO
        CREATE VIEW dbo.VW_SYS AS SELECT e.EMPNO, o.name FROM dbo.EMPMST01 e CROSS JOIN sys.objects o;
        GO
        CREATE VIEW dbo.VW_SYSONLY AS SELECT name FROM sys.objects;
        GO
        CREATE TABLE dbo.DOCS (Id int, Body xml);
        GO
        CREATE VIEW dbo.VW_XML AS SELECT d.Body.value('(/a)[1]', 'int') AS A, n.c.value('.', 'int') AS B
            FROM dbo.DOCS d CROSS APPLY d.Body.nodes('/a') n(c);
        GO
        CREATE VIEW dbo.VW_JOINED AS SELECT STUFF((SELECT N',' + EMPNM FROM dbo.EMPMST01 FOR XML PATH(''), TYPE)
            .value('.', 'nvarchar(max)'), 1, 1, N'') AS NAMES;
        GO
        CREATE TABLE dbo.PRICE (Id int PRIMARY KEY, Amt int,
            f datetime2 GENERATED ALWAYS AS ROW START NOT NULL, t datetime2 GENERATED ALWAYS AS ROW END NOT NULL,
            PERIOD FOR SYSTEM_TIME (f, t)) WITH (SYSTEM_VERSIONING = ON (HISTORY_TABLE = dbo.PRICE_HIST));
        """;
}

[CollectionDefinition("sql")]
public sealed class SqlCollection : ICollectionFixture<ErpDatabase>;
