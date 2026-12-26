using Docent.Core;
using Npgsql;

namespace Docent.Postgres.Tests;

[Collection("pg")]
public sealed class PreflightTests(Server db)
{
    private Task<PreflightReport> Check(string? connection = null) =>
        new PostgresPreflight(connection ?? db.Reader).CheckAsync(default);

    [LiveFact]
    public async Task The_least_privilege_script_passes()
    {
        var report = await Check();
        Assert.True(report.Safe, report.Text);
        Assert.DoesNotContain("could not", report.Text);
        Assert.Contains("Also checked: ", report.Text);
    }

    [LiveFact]
    public async Task A_superuser_is_refused()
    {
        var report = await Check(db.AdminConnection);
        Assert.False(report.Safe);
        Assert.Contains("the role has SUPERUSER", report.Findings);
        Assert.DoesNotContain(report.Findings, f => f.Contains("could not check"));
    }

    // {u} is the login. Arguments: what to run as admin, how to undo it, text the report must contain.
    [LiveTheory]
    [InlineData("ALTER ROLE {u} CREATEDB", "ALTER ROLE {u} NOCREATEDB", "CREATEDB")]
    [InlineData("ALTER ROLE {u} CREATEROLE", "ALTER ROLE {u} NOCREATEROLE", "CREATEROLE")]
    [InlineData("ALTER ROLE {u} BYPASSRLS", "ALTER ROLE {u} NOBYPASSRLS", "BYPASSRLS")]
    [InlineData("ALTER ROLE {u} REPLICATION", "ALTER ROLE {u} NOREPLICATION", "REPLICATION")]
    [InlineData("GRANT pg_write_all_data TO {u}", "REVOKE pg_write_all_data FROM {u}", "member of role pg_write_all_data")]
    [InlineData("GRANT pg_read_all_data TO {u}", "REVOKE pg_read_all_data FROM {u}", "member of role pg_read_all_data")]
    [InlineData("CREATE ROLE {u}_a; CREATE ROLE {u}_b; GRANT pg_execute_server_program TO {u}_b; GRANT {u}_b TO {u}_a; GRANT {u}_a TO {u}",
        "DROP ROLE {u}_a; DROP ROLE {u}_b", "member of role pg_execute_server_program")]
    [InlineData("GRANT INSERT ON salhdr TO {u}", "REVOKE INSERT ON salhdr FROM {u}", "INSERT on public.salhdr")]
    [InlineData("GRANT DELETE ON salhdr TO PUBLIC", "REVOKE DELETE ON salhdr FROM PUBLIC", "DELETE on public.salhdr")]
    [InlineData("GRANT TRUNCATE ON salhdr TO {u}", "REVOKE TRUNCATE ON salhdr FROM {u}", "TRUNCATE on public.salhdr")]
    [InlineData("GRANT TRIGGER ON salhdr TO {u}", "REVOKE TRIGGER ON salhdr FROM {u}", "TRIGGER on public.salhdr")]
    [InlineData("GRANT UPDATE (remark) ON salhdr TO {u}", "REVOKE UPDATE (remark) ON salhdr FROM {u}", "UPDATE on columns of public.salhdr")]
    [InlineData("GRANT SELECT ON salhdr TO {u} WITH GRANT OPTION", "REVOKE GRANT OPTION FOR SELECT ON salhdr FROM {u}", "GRANT OPTION on public.salhdr")]
    [InlineData("CREATE SEQUENCE sq; GRANT USAGE ON SEQUENCE sq TO {u}", "DROP SEQUENCE sq", "advance sequence public.sq")]
    [InlineData("GRANT CREATE ON SCHEMA public TO PUBLIC", "REVOKE CREATE ON SCHEMA public FROM PUBLIC", "CREATE on schema public")]
    [InlineData("GRANT CREATE ON DATABASE {db} TO {u}", "REVOKE CREATE ON DATABASE {db} FROM {u}", "CREATE on database")]
    [InlineData("GRANT TEMPORARY ON DATABASE {db} TO PUBLIC", "REVOKE TEMPORARY ON DATABASE {db} FROM PUBLIC", "TEMPORARY on database")]
    [InlineData("CREATE TABLE owned (a int); ALTER TABLE owned OWNER TO {u}", "DROP TABLE owned", "owns table public.owned")]
    [InlineData("CREATE FUNCTION sd() RETURNS void LANGUAGE sql SECURITY DEFINER AS 'DELETE FROM salhdr WHERE false'",
        "DROP FUNCTION sd()", "SECURITY DEFINER function public.sd()")]
    [InlineData("GRANT EXECUTE ON FUNCTION pg_read_file(text) TO {u}", "REVOKE EXECUTE ON FUNCTION pg_read_file(text) FROM {u}", "pg_read_file")]
    [InlineData("GRANT EXECUTE ON FUNCTION lo_create(oid) TO PUBLIC", "REVOKE EXECUTE ON FUNCTION lo_create(oid) FROM PUBLIC", "lo_create")]
    [InlineData("ALTER DEFAULT PRIVILEGES GRANT INSERT ON TABLES TO PUBLIC",
        "ALTER DEFAULT PRIVILEGES REVOKE INSERT ON TABLES FROM PUBLIC", "new objects will give PUBLIC INSERT")]
    [InlineData("GRANT SET ON PARAMETER session_replication_role TO {u}",
        "REVOKE SET ON PARAMETER session_replication_role FROM {u}", "session_replication_role")]
    [InlineData("CREATE EXTENSION postgres_fdw; CREATE SERVER far FOREIGN DATA WRAPPER postgres_fdw; GRANT USAGE ON FOREIGN SERVER far TO {u}",
        "DROP SERVER far; DROP EXTENSION postgres_fdw", "foreign server far")]
    [InlineData("CREATE EXTENSION dblink", "DROP EXTENSION dblink", "opens its own connections")]
    [InlineData("SELECT lo_create(424242); GRANT UPDATE ON LARGE OBJECT 424242 TO {u}", "SELECT lo_unlink(424242)", "large object 424242")]
    public async Task Anything_that_could_write_is_refused(string grant, string revoke, string expected)
    {
        string Fill(string sql) => sql.Replace("{u}", db.Login).Replace("{db}", db.Database);
        await db.Admin(Fill(grant));
        try
        {
            var report = await Check();
            Assert.False(report.Safe, report.Text);
            Assert.Contains(expected, report.Text);
        }
        finally { await db.Admin(Fill(revoke)); }
    }

    [LiveFact]
    public async Task Write_rights_in_another_database_are_refused()
    {
        var other = db.Database + "_other";
        await Server.Execute(Live.Admin!, $"CREATE DATABASE {other}");
        try
        {
            var there = new NpgsqlConnectionStringBuilder(Live.Admin) { Database = other }.ConnectionString;
            await Server.Execute(there, $"CREATE TABLE t (a int); GRANT INSERT ON t TO {db.Login}");
            var report = await Check();
            Assert.False(report.Safe, report.Text);
            Assert.Contains($"[{other}] has INSERT on public.t", report.Findings);
        }
        finally { await Server.Execute(Live.Admin!, $"DROP DATABASE {other} WITH (FORCE)"); }
    }

    [LiveFact]
    public async Task A_login_that_cannot_connect_is_unsafe_and_nothing_leaks()
    {
        var bad = new NpgsqlConnectionStringBuilder(db.Reader) { Password = "Secret_Wrong_1!" }.ConnectionString;
        var report = await Check(bad);
        Assert.False(report.Safe);
        Assert.DoesNotContain("Secret_Wrong", report.Text);
        Assert.DoesNotContain(db.Login, report.Text);
    }
}
