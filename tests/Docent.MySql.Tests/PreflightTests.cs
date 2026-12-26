using Docent.Core;

namespace Docent.MySql.Tests;

[Collection("mysql")]
public sealed class PreflightTests(ErpDatabase db)
{
    [LiveFact]
    public async Task The_script_user_is_safe_and_the_report_carries_no_password()
    {
        var report = await new MySqlPreflight(db.ReaderConnection, db.Policy).CheckAsync(default);
        Assert.True(report.Safe, report.Text);
        Assert.DoesNotContain("too wide", report.Text);
        Assert.DoesNotContain(db.Password, report.Text);
    }

    // Each case starts from the script's user and adds one thing. {D} database, {U} user, {O} other database.
    [LiveTheory]
    [InlineData("global privilege FILE", "GRANT FILE ON *.* TO {U}")]
    [InlineData("global privilege SELECT", "GRANT SELECT ON *.* TO {U}")]
    [InlineData("global privilege PROCESS", "GRANT PROCESS ON *.* TO {U}")]
    [InlineData("global privilege SYSTEM_VARIABLES_ADMIN", "GRANT SYSTEM_VARIABLES_ADMIN ON *.* TO {U}")]
    [InlineData("can grant its rights", "GRANT SELECT ON {D}.SALHDR TO {U} WITH GRANT OPTION")]
    [InlineData("has INSERT on", "GRANT INSERT ON {D}.SALHDR TO {U}")]
    [InlineData("can write to", "GRANT UPDATE (REMARK) ON {D}.SALHDR TO {U}")]
    [InlineData("has DELETE on", "GRANT DELETE ON {D}.SALHDR TO {U}")]
    [InlineData("has CREATE TEMPORARY TABLES", "GRANT CREATE TEMPORARY TABLES ON {D}.* TO {U}")]
    [InlineData("has LOCK TABLES", "GRANT LOCK TABLES ON {D}.* TO {U}")]
    [InlineData("has EXECUTE", "GRANT EXECUTE ON FUNCTION {D}.FN_PAN TO {U}")]
    [InlineData("system database", "GRANT SELECT ON mysql.user TO {U}")]
    [InlineData("a role", "CREATE ROLE IF NOT EXISTS docent_test_role", "GRANT docent_test_role TO {U}")]
    [InlineData("PROXY", "GRANT PROXY ON ''@'' TO {U}")]
    [InlineData("VW_EMP", "GRANT SELECT, SHOW VIEW ON {D}.VW_EMP TO {U}")]
    [InlineData("VW_BANK", "GRANT SELECT ON {D}.VW_BANK TO {U}")]
    [InlineData("VW_OVER", "GRANT SELECT, SHOW VIEW ON {D}.VW_OVER TO {U}")]
    [InlineData("VW_EMP", "GRANT SELECT, SHOW VIEW ON {D}.VW_INV_OVER_DEF TO {U}",
        "GRANT SELECT, SHOW VIEW ON {D}.VW_EMP TO {U}")]
    [InlineData("VW_FN", "GRANT SELECT, SHOW VIEW ON {D}.VW_FN TO {U}")]
    [InlineData("VW_SYS", "GRANT SELECT, SHOW VIEW ON {D}.VW_SYS TO {U}")]
    [InlineData("VW_SUB", "GRANT SELECT, SHOW VIEW ON {D}.VW_SUB TO {U}")]
    [InlineData("VW_CTE", "GRANT SELECT, SHOW VIEW ON {D}.VW_CTE TO {U}")]
    [InlineData("VW_UNION", "GRANT SELECT, SHOW VIEW ON {D}.VW_UNION TO {U}")]
    [InlineData("VW_EXISTS", "GRANT SELECT, SHOW VIEW ON {D}.VW_EXISTS TO {U}")]
    [InlineData("MERGE or federated", "CREATE TABLE {D}.m1 (i int) ENGINE=MyISAM",
        "CREATE TABLE {D}.mm (i int) ENGINE=MERGE UNION=({D}.m1)", "GRANT SELECT ON {D}.mm TO {U}")]
    [InlineData("histogram", "ANALYZE TABLE {D}.EMPMST01 UPDATE HISTOGRAM ON PANNO")]
    public async Task One_extra_right_is_unsafe(string expected, params string[] extra)
    {
        var login = db.Login + "_p";
        try
        {
            await Create(login);
            foreach (var sql in extra)
                await db.Admin(sql.Replace("{D}", $"`{db.Database}`").Replace("{O}", $"`{db.Other}`").Replace("{U}", $"'{login}'@'%'"));
            var report = await new MySqlPreflight(db.ConnectionFor(login)).CheckAsync(default);
            Assert.False(report.Safe, report.Text);
            Assert.Contains(expected, report.Text);
        }
        finally
        {
            await db.Admin($"DROP USER IF EXISTS '{login}'@'%'");
            await db.Admin("DROP ROLE IF EXISTS docent_test_role");
            await db.Sa("DROP TABLE IF EXISTS mm, m1");
            await db.Sa("ANALYZE TABLE EMPMST01 DROP HISTOGRAM ON PANNO");
        }
    }

    // SHOW GRANTS says nothing about any of these.
    [LiveTheory]
    [InlineData("can write to", "GRANT INSERT ON {D}.* TO ''@'%'")]
    [InlineData("can delete from", "GRANT DELETE ON {D}.* TO ''@'%'")]
    [InlineData("can run or change routine", "GRANT EXECUTE ON {D}.* TO ''@'%'")]
    [InlineData("which no grant to this user names", "GRANT SELECT ON {O}.* TO ''@'%'")]
    public async Task A_grant_to_the_anonymous_account_is_noticed(string expected, string grant)
    {
        var login = db.Login + "_n";
        try
        {
            await Create(login);
            // The script refuses to run once the anonymous account has grants, so they come afterwards.
            await db.Admin("CREATE USER ''@'%'");
            // A grant of its own on a database hides the anonymous one, so this user has table grants only.
            await db.Admin(grant.Replace("{D}", $"`{db.Database}`").Replace("{O}", $"`{db.Other}`"));
            var report = await new MySqlPreflight(db.ConnectionFor(login)).CheckAsync(default);
            Assert.False(report.Safe, report.Text);
            Assert.Contains(expected, report.Text);
        }
        finally
        {
            await db.Admin("DROP USER IF EXISTS ''@'%'");
            await db.Admin($"DROP USER IF EXISTS '{login}'@'%'");
        }
    }

    [LiveFact]
    public async Task A_grant_wider_than_the_config_is_reported()
    {
        var login = db.Login + "_w";
        try
        {
            await Create(login);
            await db.Admin($"GRANT SELECT ON `{db.Database}`.BANKDTL TO '{login}'@'%'");
            var report = await new MySqlPreflight(db.ConnectionFor(login), db.Policy).CheckAsync(default);
            Assert.Contains("can still read " + db.T("BANKDTL"), report.Text);
        }
        finally
        {
            await db.Admin($"DROP USER IF EXISTS '{login}'@'%'");
            await db.Sa("ANALYZE TABLE BANKDTL DROP HISTOGRAM ON ACNO");
        }
    }

    [LiveFact]
    public async Task A_server_in_ansi_quotes_mode_changes_nothing()
    {
        await using var connection = new MySqlConnector.MySqlConnection(Live.Admin + ";Pooling=false;AllowUserVariables=true");
        await connection.OpenAsync();
        await new MySqlConnector.MySqlCommand("SET @before = @@GLOBAL.sql_mode; SET GLOBAL sql_mode = 'ANSI'", connection)
            .ExecuteNonQueryAsync();
        try
        {
            var report = await new MySqlPreflight(db.ReaderConnection, db.Policy).CheckAsync(default);
            Assert.True(report.Safe, report.Text);
            var catalog = await MySqlCatalog.LoadAsync(db.ReaderConnection, default);
            Assert.NotNull(catalog.Find(db.T("VW_SAL2")));
        }
        finally
        {
            await new MySqlConnector.MySqlCommand("SET GLOBAL sql_mode = @before", connection).ExecuteNonQueryAsync();
        }
    }

    [LiveFact]
    public async Task An_administrator_is_unsafe()
    {
        var report = await new MySqlPreflight(Live.Admin + $";Database={db.Database}").CheckAsync(default);
        Assert.False(report.Safe);
    }

    [Fact]
    public async Task No_server_is_unsafe_and_says_nothing_about_the_connection_string()
    {
        var report = await new MySqlPreflight("Server=127.0.0.1;Port=1;User ID=someone;Password=hunter2;Database=erp")
            .CheckAsync(default);
        Assert.False(report.Safe);
        Assert.DoesNotContain("hunter2", report.Text);
    }

    private Task Create(string login) =>
        db.RunScript(LeastPrivilegeScript.For(db.Database, login, null, db.Policy.DenyTables, db.Policy.DenyColumns));
}
