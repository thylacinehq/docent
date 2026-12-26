using Microsoft.Data.SqlClient;

namespace Docent.SqlServer.Tests;

[Collection("sql")]
public sealed class PreflightTests(ErpDatabase db)
{
    [LiveFact]
    public async Task The_least_privilege_script_passes()
    {
        var report = await new SqlServerPreflight(db.ReaderConnection).CheckAsync(default);
        Assert.True(report.Safe, report.Text);
        Assert.Contains("SAFE", report.Text);
        Assert.Contains(db.Other, (await new SqlServerPreflight(Live.Sa!).CheckAsync(default)).Text);
    }

    // Backs the one exception the object check makes: the server reports INSERT here but never allows it.
    [LiveFact]
    public async Task Nobody_can_insert_into_a_temporal_history_table()
    {
        var error = await Assert.ThrowsAsync<SqlException>(() =>
            db.Sa("INSERT dbo.PRICE_HIST VALUES (1, 1, '2020-01-01', '2020-01-02')"));
        Assert.Equal(13559, error.Number);
    }

    [LiveFact]
    public async Task Sa_is_refused()
    {
        var report = await new SqlServerPreflight(db.SaConnection).CheckAsync(default);
        Assert.False(report.Safe);
        Assert.Contains(report.Findings, f => f.Contains("sysadmin"));
    }

    // Arguments: what to grant, how to undo it, text the report must contain. {u} is the login and user name.
    [LiveTheory]
    [InlineData("ALTER ROLE db_datawriter ADD MEMBER {u}", "ALTER ROLE db_datawriter DROP MEMBER {u}", "db_datawriter")]
    [InlineData("ALTER ROLE db_owner ADD MEMBER {u}", "ALTER ROLE db_owner DROP MEMBER {u}", "db_owner")]
    [InlineData("ALTER ROLE db_ddladmin ADD MEMBER {u}", "ALTER ROLE db_ddladmin DROP MEMBER {u}", "db_ddladmin")]
    [InlineData("GRANT INSERT ON dbo.SALHDR TO {u}", "REVOKE INSERT ON dbo.SALHDR FROM {u}", "INSERT on dbo.SALHDR")]
    [InlineData("GRANT UPDATE ON dbo.SALHDR (REMARK) TO {u}", "REVOKE UPDATE ON dbo.SALHDR (REMARK) FROM {u}", "column dbo.SALHDR.REMARK")]
    // The column check only looks at objects with a permission on a single column, so each way to have one.
    [InlineData("CREATE ROLE clerks; GRANT UPDATE ON dbo.SALHDR (REMARK) TO clerks; ALTER ROLE clerks ADD MEMBER {u}",
        "ALTER ROLE clerks DROP MEMBER {u}; REVOKE UPDATE ON dbo.SALHDR (REMARK) FROM clerks; DROP ROLE clerks", "column dbo.SALHDR.REMARK")]
    [InlineData("CREATE ROLE outer1; CREATE ROLE inner1; ALTER ROLE outer1 ADD MEMBER inner1; ALTER ROLE inner1 ADD MEMBER {u}; "
            + "GRANT UPDATE ON dbo.SALHDR (REMARK) TO outer1",
        "REVOKE UPDATE ON dbo.SALHDR (REMARK) FROM outer1; ALTER ROLE inner1 DROP MEMBER {u}; "
            + "ALTER ROLE outer1 DROP MEMBER inner1; DROP ROLE inner1; DROP ROLE outer1", "column dbo.SALHDR.REMARK")]
    [InlineData("GRANT UPDATE ON dbo.SALHDR (REMARK) TO public", "REVOKE UPDATE ON dbo.SALHDR (REMARK) FROM public",
        "column dbo.SALHDR.REMARK")]
    [InlineData("GRANT UPDATE ON dbo.VW_EMP (EMPNM) TO {u}", "REVOKE UPDATE ON dbo.VW_EMP (EMPNM) FROM {u}",
        "column dbo.VW_EMP.EMPNM")]
    // The deny makes the table as a whole answer no, while the other columns can still be written.
    [InlineData("GRANT UPDATE ON dbo.SALHDR TO {u}; DENY UPDATE ON dbo.SALHDR (NETAMT) TO {u}",
        "REVOKE UPDATE ON dbo.SALHDR (NETAMT) FROM {u}; REVOKE UPDATE ON dbo.SALHDR FROM {u}", "column dbo.SALHDR.REMARK")]
    [InlineData("GRANT DELETE ON SCHEMA::hidden TO {u}", "REVOKE DELETE ON SCHEMA::hidden FROM {u}", "DELETE on schema hidden")]
    [InlineData("GRANT ALTER ON dbo.SALHDR TO {u}", "REVOKE ALTER ON dbo.SALHDR FROM {u}", "ALTER on dbo.SALHDR")]
    [InlineData("GRANT TAKE OWNERSHIP ON dbo.SALHDR TO {u}", "REVOKE TAKE OWNERSHIP ON dbo.SALHDR FROM {u}", "TAKE OWNERSHIP")]
    [InlineData("GRANT EXECUTE TO {u}", "REVOKE EXECUTE FROM {u}", "database permission EXECUTE")]
    [InlineData("GRANT EXECUTE ON dbo.FN_UPPER TO {u}", "REVOKE EXECUTE ON dbo.FN_UPPER FROM {u}", "EXECUTE on dbo.FN_UPPER")]
    [InlineData("GRANT UPDATE ON dbo.SALHDR (REMARK) TO {u}; IF CAST(SERVERPROPERTY('ProductMajorVersion') AS int) >= 16 EXEC(N'DENY VIEW SECURITY DEFINITION TO {u}')",
        "IF CAST(SERVERPROPERTY('ProductMajorVersion') AS int) >= 16 EXEC(N'REVOKE VIEW SECURITY DEFINITION TO {u}'); REVOKE UPDATE ON dbo.SALHDR (REMARK) FROM {u}", "column dbo.SALHDR.REMARK")]
    [InlineData("GRANT UPDATE ON dbo.SALHDR (REMARK) TO {u}; IF CAST(SERVERPROPERTY('ProductMajorVersion') AS int) >= 16 EXEC(N'DENY VIEW SECURITY DEFINITION TO public')",
        "IF CAST(SERVERPROPERTY('ProductMajorVersion') AS int) >= 16 EXEC(N'REVOKE VIEW SECURITY DEFINITION TO public'); REVOKE UPDATE ON dbo.SALHDR (REMARK) FROM {u}", "column dbo.SALHDR.REMARK")]
    [InlineData("DENY VIEW DEFINITION TO {u}",
        "REVOKE VIEW DEFINITION TO {u}; GRANT VIEW DEFINITION TO {u}", "rights cannot be checked")]
    [InlineData("DENY VIEW DEFINITION ON dbo.SALHDR TO {u}",
        "REVOKE VIEW DEFINITION ON dbo.SALHDR FROM {u}", "rights cannot be checked")]
    [InlineData("GRANT EXECUTE ON dbo.FN_UPPER TO public", "REVOKE EXECUTE ON dbo.FN_UPPER FROM public", "EXECUTE on dbo.FN_UPPER")]
    [InlineData("GRANT CREATE TABLE TO {u}", "REVOKE CREATE TABLE FROM {u}", "CREATE TABLE")]
    [InlineData("GRANT UNMASK TO {u}", "REVOKE UNMASK FROM {u}", "UNMASK")]
    [InlineData("CREATE USER victim WITHOUT LOGIN; GRANT IMPERSONATE ON USER::victim TO {u}", "REVOKE IMPERSONATE ON USER::victim FROM {u}; DROP USER victim", "IMPERSONATE on database principal victim")]
    [InlineData("CREATE ROLE clerks; GRANT INSERT ON dbo.SALHDR TO clerks; ALTER ROLE clerks ADD MEMBER {u}",
        "ALTER ROLE clerks DROP MEMBER {u}; REVOKE INSERT ON dbo.SALHDR FROM clerks; DROP ROLE clerks", "INSERT on dbo.SALHDR")]
    [InlineData("CREATE SCHEMA owned AUTHORIZATION {u}", "DROP SCHEMA owned", "on schema owned")]
    [InlineData("ALTER USER {u} WITH DEFAULT_SCHEMA = hidden", "ALTER USER {u} WITH DEFAULT_SCHEMA = dbo",
        "default schema is hidden")]
    public async Task A_database_setting_that_is_not_allowed_is_refused(string grant, string revoke, string expected)
    {
        var user = $"[{db.Login}]";
        // CREATE SCHEMA must be alone in its batch, which each of these strings already is.
        await db.Sa(grant.Replace("{u}", user));
        try { await AssertRefused(expected); }
        finally { await db.Sa(revoke.Replace("{u}", user)); }
    }

    [LiveTheory]
    [InlineData("ALTER SERVER ROLE sysadmin ADD MEMBER {u}", "ALTER SERVER ROLE sysadmin DROP MEMBER {u}", "server role sysadmin")]
    [InlineData("ALTER SERVER ROLE securityadmin ADD MEMBER {u}", "ALTER SERVER ROLE securityadmin DROP MEMBER {u}", "securityadmin")]
    [InlineData("GRANT ALTER ANY LOGIN TO {u}", "REVOKE ALTER ANY LOGIN FROM {u}", "ALTER ANY LOGIN")]
    [InlineData("GRANT VIEW SERVER STATE TO {u}", "REVOKE VIEW SERVER STATE FROM {u}", "VIEW SERVER STATE")]
    [InlineData("CREATE LOGIN {u}_v WITH PASSWORD = 'Vc_Pa55!word'; GRANT IMPERSONATE ON LOGIN::{u}_v TO {u}",
        "REVOKE IMPERSONATE ON LOGIN::{u}_v FROM {u}; DROP LOGIN {u}_v", "IMPERSONATE on login")]
    public async Task A_server_right_is_refused(string grant, string revoke, string expected)
    {
        string Fill(string sql) => sql.Replace("{u}_v", $"[{db.Login}_v]").Replace("{u}", $"[{db.Login}]");
        await db.Server(Fill(grant));
        try { await AssertRefused(expected); }
        finally { await db.Server(Fill(revoke)); }
    }

    [LiveFact]
    public async Task Write_rights_in_another_database_are_refused()
    {
        var user = $"[{db.Login}]";
        await db.Server($"USE [{db.Other}]; CREATE USER {user} FOR LOGIN {user}; ALTER ROLE db_datawriter ADD MEMBER {user}");
        try { await AssertRefused($"[{db.Other}] member of database role db_datawriter"); }
        finally { await db.Server($"USE [{db.Other}]; DROP USER {user}"); }
    }

    // The system databases grant public a lot by design; anything given to this user or a role of theirs counts.
    [LiveTheory]
    [InlineData("msdb", "ALTER ROLE SQLAgentUserRole ADD MEMBER {u}", "SELECT 1", "member of database role SQLAgentUserRole")]
    [InlineData("msdb", "ALTER ROLE DatabaseMailUserRole ADD MEMBER {u}", "SELECT 1", "member of database role DatabaseMailUserRole")]
    [InlineData("msdb", "GRANT INSERT ON dbo.sysmail_profile TO {u}", "SELECT 1", "was granted INSERT on OBJECT_OR_COLUMN dbo.sysmail_profile")]
    [InlineData("master", "GRANT EXECUTE ON sys.xp_fileexist TO {u}", "SELECT 1", "was granted EXECUTE")]
    [InlineData("master", "CREATE PROCEDURE dbo.{p} AS SELECT 1", "GRANT EXECUTE ON dbo.{p} TO {u}", "EXECUTE on dbo.docent_reader")]
    public async Task A_right_in_a_system_database_is_refused(string database, string first, string second, string expected)
    {
        var user = $"[{db.Login}]";
        var procedure = db.Login + "_proc";
        string In(string sql) => $"USE [{database}]; EXEC(N'{sql.Replace("{u}", user).Replace("{p}", procedure).Replace("'", "''")}')";
        await db.Server(In("CREATE USER {u} FOR LOGIN {u}"));
        try
        {
            await db.Server(In(first));
            await db.Server(In(second));
            await AssertRefused($"[{database}] ");
            await AssertRefused(expected);
        }
        finally
        {
            await db.Server($"USE [{database}]; DROP PROCEDURE IF EXISTS dbo.[{procedure}]; DROP USER {user}");
        }
    }

    // SSMS installs its diagram procedures like this: marked as shipped, open to public, running as dbo.
    [LiveFact]
    public async Task A_procedure_marked_as_shipped_that_the_login_can_run_is_refused()
    {
        await db.Sa("CREATE TABLE dbo.DIAG (a int)");
        await db.Sa("CREATE PROCEDURE dbo.sp_fakediagram WITH EXECUTE AS 'dbo' AS INSERT dbo.DIAG VALUES (1)");
        try
        {
            await db.Sa("GRANT EXECUTE ON dbo.sp_fakediagram TO public");
            await db.Sa("EXEC sys.sp_MS_marksystemobject N'dbo.sp_fakediagram'");

            // It really does write.
            await using (var reader = new SqlConnection(db.ReaderConnection))
            {
                await reader.OpenAsync();
                await using var call = new SqlCommand("EXEC dbo.sp_fakediagram", reader);
                await call.ExecuteNonQueryAsync();
            }
            Assert.Equal(1, await db.Scalar("SELECT COUNT(*) FROM dbo.DIAG"));

            await AssertRefused("EXECUTE on dbo.sp_fakediagram");
        }
        finally
        {
            await db.Sa("DROP PROCEDURE dbo.sp_fakediagram");
            await db.Sa("DROP TABLE dbo.DIAG");
        }
    }

    // Ownership gives the right to drop without any row in sys.database_permissions.
    [LiveTheory]
    [InlineData("CREATE TYPE dbo.T_OWNED FROM int", "TYPE::dbo.T_OWNED", "DROP TYPE dbo.T_OWNED", "owns type T_OWNED")]
    [InlineData("CREATE XML SCHEMA COLLECTION dbo.X_OWNED AS N'<schema xmlns=\"http://www.w3.org/2001/XMLSchema\"><element name=\"a\" type=\"int\"/></schema>'",
        "XML SCHEMA COLLECTION::dbo.X_OWNED", "DROP XML SCHEMA COLLECTION dbo.X_OWNED", "owns XML schema collection X_OWNED")]
    [InlineData("CREATE CERTIFICATE C_OWNED ENCRYPTION BY PASSWORD = 'Ce_Pa55!word' WITH SUBJECT = 'x'",
        "CERTIFICATE::C_OWNED", "DROP CERTIFICATE C_OWNED", "owns certificate C_OWNED")]
    public async Task Owning_something_is_refused(string create, string securable, string drop, string expected)
    {
        await db.Sa(create);
        try
        {
            await db.Sa($"ALTER AUTHORIZATION ON {securable} TO [{db.Login}]");
            await AssertRefused(expected);
        }
        finally { await db.Sa(drop); }
    }

    [LiveFact]
    public async Task A_login_that_cannot_connect_is_unsafe_and_nothing_leaks()
    {
        var bad = new SqlConnectionStringBuilder(db.ReaderConnection) { Password = "Secret_Wrong_1!" }.ConnectionString;
        var report = await new SqlServerPreflight(bad).CheckAsync(default);
        Assert.False(report.Safe);
        Assert.DoesNotContain("Secret_Wrong", report.Text);
        Assert.DoesNotContain(db.Login, report.Text);
    }

    private async Task AssertRefused(string expected)
    {
        // A pooled connection keeps the role membership it logged in with.
        SqlConnection.ClearAllPools();
        var report = await new SqlServerPreflight(db.ReaderConnection).CheckAsync(default);
        SqlConnection.ClearAllPools();
        Assert.False(report.Safe, report.Text);
        Assert.Contains(expected, report.Text);
    }
}
