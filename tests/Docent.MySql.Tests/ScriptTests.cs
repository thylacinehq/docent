using Docent.Core;
using MySqlConnector;

namespace Docent.MySql.Tests;

/// <summary>What the script leaves out must be refused by MySQL itself, without the gate.</summary>
[Collection("mysql")]
public sealed class ScriptTests(ErpDatabase db)
{
    // 1142 table, 1143 column, 1356 view whose invoker lacks rights, 1370 routine, 1044 database.
    private static bool Refused(int error) => error is 1142 or 1143 or 1356 or 1370 or 1044;

    [LiveFact]
    public async Task The_server_refuses_every_way_to_what_is_denied()
    {
        var wrong = new List<string>();
        foreach (var sql in new[]
        {
            "SELECT PANNO FROM EMPMST01", "SELECT * FROM EMPMST01", "SELECT PAN_COPY FROM EMPMST01",
            "SELECT PAN_UP FROM EMPMST01", "SELECT EMPNO FROM EMPMST01 WHERE PANNO LIKE 'CANARY%'",
            "SELECT EMPNO FROM EMPMST01 ORDER BY PANNO", "SELECT ACNO FROM BANKDTL", "SELECT COUNT(*) FROM BANKDTL",
            "SELECT PANNO FROM VW_EMP", "SELECT EMPNO FROM VW_EMP", "SELECT PANNO FROM VW_INV_PAN",
            "SELECT PANNO FROM VW_INV_OVER_DEF", "SELECT PANNO FROM VW_OVER", "SELECT ACNO FROM VW_BANK",
            "SELECT Secret FROM VW_XDB", $"SELECT Secret FROM `{db.Other}`.Elsewhere", "SELECT HISTOGRAM FROM VW_SYS",
            "SELECT P FROM VW_FN", "SELECT A FROM VW_SUB", "SELECT PANNO FROM VW_CTE",
            "SELECT V FROM VW_UNION", "SELECT DOCNO FROM VW_EXISTS", "SELECT FN_PAN(1)", "SELECT User FROM mysql.user", "SELECT LOAD_FILE('/etc/passwd') FROM mysql.db",
        })
            if (await db.Error(sql) is var number && !Refused(number)) wrong.Add($"{number}: {sql}");
        Assert.Empty(wrong);
    }

    [LiveTheory]
    [InlineData("SELECT EMPNO, EMPNM, BASSAL, NEXTNO FROM EMPMST01")]
    [InlineData("SELECT DOCNO, NETAMT, REMARK FROM SALHDR")]
    [InlineData("SELECT DOCNO, NETAMT FROM VW_SAL")]
    [InlineData("SELECT DOCNO FROM VW_SAL2")]
    [InlineData("SELECT DOCNO FROM VW_DIAMOND")]
    [InlineData("SELECT EMPNO, EMPNM FROM VW_INV_NAMES")]
    public async Task What_is_not_denied_can_be_read(string sql) => Assert.Equal(0, await db.Error(sql));

    [LiveTheory]
    [InlineData("INSERT SALHDR (DOCNO) VALUES (99)")]
    [InlineData("UPDATE SALHDR SET REMARK = 'x'")]
    [InlineData("DELETE FROM SALHDR")]
    [InlineData("CREATE TABLE x (i int)")]
    [InlineData("CREATE TEMPORARY TABLE x (i int)")]
    [InlineData("DROP TABLE SALHDR")]
    [InlineData("LOCK TABLES SALHDR READ")]
    [InlineData("SELECT DOCNO FROM SALHDR FOR UPDATE")]
    public async Task The_user_cannot_write_or_lock(string sql) => Assert.NotEqual(0, await db.Error(sql));

    [LiveFact]
    public async Task Histograms_of_denied_data_are_dropped_and_no_value_of_them_can_be_read()
    {
        await using var connection = new MySqlConnection(db.ReaderConnection);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(
            "SELECT CONCAT(TABLE_NAME, '.', COLUMN_NAME) FROM information_schema.COLUMN_STATISTICS WHERE SCHEMA_NAME = DATABASE()",
            connection);
        var seen = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) seen.Add(reader.GetString(0));
        Assert.Equal(["EMPMST01.BASSAL"], seen);
    }

    [LiveFact]
    public async Task A_name_that_does_not_exist_grants_nothing()
    {
        var login = db.Login + "_x";
        try
        {
            var script = LeastPrivilegeScript.For(db.Database, login, denyColumns: [new(db.T("EMPMST01"), "PANN0")]);
            var e = await Assert.ThrowsAsync<MySqlException>(() => db.RunScript(script));
            Assert.Contains("not found", e.Message);
            Assert.NotEqual(0, await db.Error("SELECT DOCNO FROM SALHDR", db.ConnectionFor(login)));
        }
        finally { await db.Admin($"DROP USER IF EXISTS '{login}'@'%'"); }
    }

    [LiveFact]
    public async Task Running_it_again_takes_back_what_is_no_longer_allowed()
    {
        var login = db.Login + "_r";
        try
        {
            await db.RunScript(LeastPrivilegeScript.For(db.Database, login));
            Assert.Equal(0, await db.Error("SELECT ACNO FROM BANKDTL", db.ConnectionFor(login)));
            await db.RunScript(LeastPrivilegeScript.For(db.Database, login, denyTables: [db.T("BANKDTL")]));
            Assert.Equal(1142, await db.Error("SELECT ACNO FROM BANKDTL", db.ConnectionFor(login)));
        }
        finally
        {
            await db.Admin($"DROP USER IF EXISTS '{login}'@'%'");
            await db.Sa("ANALYZE TABLE BANKDTL DROP HISTOGRAM ON ACNO");
        }
    }

    [LiveFact]
    public async Task It_refuses_to_run_while_the_anonymous_account_has_grants()
    {
        var login = db.Login + "_a";
        try
        {
            await db.Admin("CREATE USER ''@'%'");
            await db.Admin($"GRANT INSERT ON `{db.Database}`.* TO ''@'%'");
            var e = await Assert.ThrowsAsync<MySqlException>(
                () => db.RunScript(LeastPrivilegeScript.For(db.Database, login)));
            Assert.Contains("anonymous", e.Message);
        }
        finally
        {
            await db.Admin("DROP USER IF EXISTS ''@'%'");
            await db.Admin($"DROP USER IF EXISTS '{login}'@'%'");
        }
    }

    [LiveFact]
    public async Task Odd_names_in_the_policy_cannot_break_out_of_the_script()
    {
        var login = db.Login + "_q";
        const string table = "odd'`\\;t";
        var quoted = "`" + table.Replace("`", "``") + "`";
        try
        {
            await db.Sa($"CREATE TABLE {quoted} (a int, `b'``\\` int)");
            await db.RunScript(LeastPrivilegeScript.For(db.Database, login,
                denyColumns: [new(db.T(table), "b'`\\")]));
            Assert.Equal(0, await db.Error($"SELECT a FROM {quoted}", db.ConnectionFor(login)));
            Assert.Equal(1143, await db.Error($"SELECT `b'``\\` FROM {quoted}", db.ConnectionFor(login)));
        }
        finally
        {
            await db.Sa($"DROP TABLE IF EXISTS {quoted}");
            await db.Admin($"DROP USER IF EXISTS '{login}'@'%'");
        }
    }

    [Fact]
    public void The_script_as_printed_has_no_usable_password_and_no_system_database()
    {
        Assert.Contains("IDENTIFIED BY CHANGE_ME;", LeastPrivilegeScript.For("erp"));
        Assert.Throws<ArgumentException>(() => LeastPrivilegeScript.For("erp", schemas: ["mysql"]));
    }
}
