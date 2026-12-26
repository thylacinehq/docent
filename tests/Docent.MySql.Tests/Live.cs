using System.Text.RegularExpressions;
using Docent.Core;
using MySqlConnector;

namespace Docent.MySql.Tests;

internal static class Live
{
    public const string Variable = "DOCENT_TEST_MYSQL";
    public static string? Admin => Environment.GetEnvironmentVariable(Variable);
    public const string SkipReason =
        "SKIPPED, NOT PASSED: set DOCENT_TEST_MYSQL to an administrator connection string for a throwaway server.";
}

public sealed class LiveFactAttribute : FactAttribute
{
    public LiveFactAttribute()
    {
        if (string.IsNullOrEmpty(Live.Admin)) Skip = Live.SkipReason;
    }
}

public sealed class LiveTheoryAttribute : TheoryAttribute
{
    public LiveTheoryAttribute()
    {
        if (string.IsNullOrEmpty(Live.Admin)) Skip = Live.SkipReason;
    }
}

/// <summary>A small fake ERP, a second database, and a user made by the real least-privilege script.</summary>
public sealed class ErpDatabase : IAsyncLifetime
{
    private readonly string _id = Guid.NewGuid().ToString("N")[..8];
    public string Password { get; } = "Rd!9" + Guid.NewGuid().ToString("N");

    public string Database => "docent_erp_" + _id;
    public string Other => "docent_other_" + _id;
    public string Login => "dr_" + _id;

    public string ReaderConnection { get; private set; } = "";

    public TableName T(string name) => new(Database, name);

    public Policy Policy => new()
    {
        DenyTables = [T("BANKDTL")],
        DenyColumns = [new(T("EMPMST01"), "PANNO")],
    };

    public async Task InitializeAsync()
    {
        if (string.IsNullOrEmpty(Live.Admin)) return;
        await Admin($"CREATE DATABASE `{Database}`");
        await Admin($"CREATE DATABASE `{Other}`");
        await Admin($"CREATE TABLE `{Other}`.Elsewhere (Id int, Secret varchar(20))");
        await Admin($"INSERT `{Other}`.Elsewhere VALUES (1, 'CANARY-OTHER')");
        foreach (var sql in Schema.Replace("{OTHER}", Other).Split("\nGO\n")) await Sa(sql);
        await RunScript(LeastPrivilegeScript.For(Database, Login, null, Policy.DenyTables, Policy.DenyColumns));
        ReaderConnection = ConnectionFor(Login);
    }

    public async Task DisposeAsync()
    {
        if (string.IsNullOrEmpty(Live.Admin)) return;
        await Admin($"DROP DATABASE IF EXISTS `{Database}`");
        await Admin($"DROP DATABASE IF EXISTS `{Other}`");
        await Admin($"DROP USER IF EXISTS '{Login}'@'%'");
    }

    public string ConnectionFor(string login) =>
        new MySqlConnectionStringBuilder(Live.Admin!) { Database = Database, UserID = login, Password = Password }
            .ConnectionString;

    public async Task RunScript(string script)
    {
        var parts = Regex.Split(script.Replace("\r\n", "\n").Replace("CHANGE_ME;", $"'{Password}';"),
            @"^DELIMITER \S+\n", RegexOptions.Multiline);
        Assert.Equal(3, parts.Length);
        parts[1] = parts[1].TrimEnd().TrimEnd('/');
        await using var connection = new MySqlConnection(
            new MySqlConnectionStringBuilder(Live.Admin!) { AllowUserVariables = true, Pooling = false }.ConnectionString);
        await connection.OpenAsync();
        foreach (var part in parts)
        {
            await using var command = new MySqlCommand(part, connection);
            await command.ExecuteNonQueryAsync();
        }
    }

    /// <summary>As the administrator, with no default database.</summary>
    public Task Admin(string sql) => Execute(Live.Admin!, sql);

    /// <summary>As the administrator, in the ERP database.</summary>
    public Task Sa(string sql) =>
        Execute(new MySqlConnectionStringBuilder(Live.Admin!) { Database = Database }.ConnectionString, sql);

    private static async Task Execute(string connectionString, string sql)
    {
        await using var connection = new MySqlConnection(
            new MySqlConnectionStringBuilder(connectionString) { Pooling = false, AllowUserVariables = true }.ConnectionString);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection) { CommandTimeout = 120 };
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>The MySQL error number, or 0 if the statement ran.</summary>
    public async Task<int> Error(string sql, string? connectionString = null)
    {
        try
        {
            await Execute(connectionString ?? ReaderConnection, sql);
            return 0;
        }
        catch (MySqlException e) { return e.Number; }
    }

    // All names and values are invented.
    private const string Schema = """
        CREATE TABLE EMPMST01 (EMPNO int PRIMARY KEY, EMPNM varchar(60), PANNO varchar(12), BASSAL decimal(12,2),
            PAN_COPY varchar(12) AS (PANNO), PAN_UP varchar(12) AS (upper(PAN_COPY)) STORED,
            NEXTNO int AS (EMPNO + 1), HID int INVISIBLE)
        GO
        INSERT EMPMST01 (EMPNO, EMPNM, PANNO, BASSAL) VALUES (1, 'Test Person One', 'CANARY1234F', 1000),
            (2, 'Test Person Two', 'CANARY999Z', 2000)
        GO
        ANALYZE TABLE EMPMST01 UPDATE HISTOGRAM ON PANNO, BASSAL
        GO
        CREATE TABLE SALHDR (DOCNO int PRIMARY KEY, EMPNO int, NETAMT decimal(12,2), REMARK varchar(100))
        GO
        INSERT SALHDR VALUES (10, 1, 900, 'ok'), (11, 2, 1800, 'ok')
        GO
        CREATE TABLE BANKDTL (EMPNO int, ACNO varchar(20))
        GO
        INSERT BANKDTL VALUES (1, 'CANARY-BANK')
        GO
        ANALYZE TABLE BANKDTL UPDATE HISTOGRAM ON ACNO
        GO
        CREATE VIEW VW_SAL AS SELECT DOCNO, NETAMT FROM SALHDR
        GO
        CREATE VIEW VW_SAL2 AS SELECT DOCNO FROM VW_SAL WHERE NETAMT > 0 WITH CHECK OPTION
        GO
        CREATE VIEW VW_EMP AS SELECT EMPNO, PANNO FROM EMPMST01
        GO
        CREATE VIEW VW_EMPNAMES AS SELECT EMPNM FROM EMPMST01
        GO
        CREATE SQL SECURITY INVOKER VIEW VW_INV_NAMES AS SELECT EMPNO, EMPNM FROM EMPMST01
        GO
        CREATE SQL SECURITY INVOKER VIEW VW_INV_PAN AS SELECT PANNO FROM EMPMST01
        GO
        CREATE SQL SECURITY INVOKER VIEW VW_INV_OVER_DEF AS SELECT PANNO FROM VW_EMP
        GO
        CREATE VIEW VW_OVER AS SELECT PANNO FROM VW_INV_PAN
        GO
        CREATE VIEW VW_BANK AS SELECT ACNO FROM BANKDTL
        GO
        CREATE VIEW VW_XDB AS SELECT Secret FROM `{OTHER}`.Elsewhere
        GO
        CREATE VIEW VW_SYS AS SELECT HISTOGRAM FROM information_schema.COLUMN_STATISTICS
        GO
        CREATE FUNCTION FN_PAN (e int) RETURNS varchar(12) READS SQL DATA
            RETURN (SELECT PANNO FROM EMPMST01 WHERE EMPNO = e)
        GO
        CREATE VIEW VW_FN AS SELECT FN_PAN(EMPNO) AS P FROM SALHDR
        GO
        CREATE VIEW VW_SUB AS SELECT DOCNO, (SELECT MAX(ACNO) FROM BANKDTL) AS A FROM SALHDR
        GO
        CREATE VIEW VW_CTE AS WITH q AS (SELECT PANNO FROM EMPMST01) SELECT PANNO FROM q
        GO
        CREATE VIEW VW_UNION AS SELECT REMARK AS V FROM SALHDR UNION SELECT ACNO FROM BANKDTL
        GO
        CREATE VIEW VW_EXISTS AS SELECT DOCNO FROM SALHDR s
            WHERE EXISTS (SELECT 1 FROM EMPMST01 e WHERE e.EMPNO = s.EMPNO AND e.PANNO LIKE 'CANARY1%')
        GO
        CREATE VIEW VW_DIAMOND AS SELECT a.DOCNO FROM VW_SAL a JOIN VW_SAL2 b ON a.DOCNO = b.DOCNO
        """;
}

[CollectionDefinition("mysql")]
public sealed class MySqlCollection : ICollectionFixture<ErpDatabase>;
