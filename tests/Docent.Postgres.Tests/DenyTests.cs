using Docent.Core;
using Npgsql;

namespace Docent.Postgres.Tests;

/// <summary>What the login script leaves out must be refused by PostgreSQL itself, without the gate.</summary>
[Collection("pg")]
public sealed class DenyTests(Server db)
{
    private static TableName T(string name, string schema = "public") => new(schema, name);

    // The SQLSTATE, or "ok" if the query ran.
    private static async Task<string> State(string connection, string sql)
    {
        try
        {
            // The statements here name tables without a schema; only the permission is being asked about.
            await Server.Execute(new NpgsqlConnectionStringBuilder(connection) { SearchPath = "public" }.ConnectionString, sql);
            return "ok";
        }
        catch (PostgresException e) { return e.SqlState; }
    }

    [LiveTheory]
    [InlineData("SELECT id FROM dn_pay")]
    [InlineData("SELECT count(*) FROM dn_pay")]
    [InlineData("SELECT id FROM \"dn s\".\"dn \"\"'odd\"")]
    [InlineData("SELECT id FROM dn_vpay")]
    [InlineData("SELECT id FROM dn_vpay2")]
    [InlineData("SELECT id FROM dn_mpay")]
    [InlineData("SELECT secret FROM dn_cust")]
    [InlineData("SELECT \"Odd \"\"' col\" FROM dn_cust")]
    [InlineData("SELECT copy FROM dn_cust")]
    [InlineData("SELECT shout FROM dn_cust")]
    [InlineData("SELECT * FROM dn_cust")]
    [InlineData("SELECT c::text FROM dn_cust c")]
    [InlineData("SELECT id FROM dn_cust WHERE secret = 'CANARY'")]
    [InlineData("SELECT query_to_xml('SELECT secret FROM dn_cust', true, false, '')")]
    [InlineData("SELECT renamed FROM dn_vsecret")]
    [InlineData("SELECT renamed FROM dn_vover")]
    [InlineData("SELECT id FROM dn_vstar")]
    [InlineData("SELECT copy FROM dn_vcopy")]
    [InlineData("SELECT whole FROM dn_vrow")]
    [InlineData("SELECT whole FROM dn_vjson")]
    [InlineData("SELECT id FROM dn_vwhere")]
    [InlineData("SELECT s FROM dn_vcte")]
    [InlineData("SELECT m FROM dn_vsub")]
    [InlineData("SELECT secret FROM dn_vinvoker")]
    [InlineData("SELECT whole FROM dn_vjoin")]
    [InlineData("SELECT docno FROM dn_vnatural")]
    [InlineData("SELECT fn_secret()")]
    [InlineData("SELECT s FROM dn_vfn")]
    [InlineData("SELECT s FROM dn_mfn")]
    [InlineData("SELECT s FROM dn_mover")]
    [InlineData("SELECT x FROM dn_mxml")]
    [InlineData("SELECT id FROM dn_part")]
    [InlineData("SELECT id FROM dn_part_2")]
    [InlineData("SELECT hidden FROM dn_ptab")]
    [InlineData("SELECT hidden FROM dn_ptab_1")]
    [InlineData("SELECT id FROM dn_base")]
    [InlineData("SELECT id FROM dn_kid")]
    public async Task The_server_refuses_every_way_to_what_is_denied(string sql) =>
        Assert.Equal("42501", await State(db.DenyReader, sql));

    [LiveTheory]
    [InlineData("SELECT id, name, safe FROM dn_cust")]
    [InlineData("SELECT count(*) FROM dn_cust")]
    [InlineData("SELECT id, name FROM dn_vname")]
    [InlineData("SELECT id, k FROM dn_ptab")]
    [InlineData("SELECT id, region FROM dn_part_1")]
    [InlineData("SELECT netamt FROM salhdr")]
    public async Task What_is_not_denied_still_reads(string sql) => Assert.Equal("ok", await State(db.DenyReader, sql));

    [LiveFact]
    public async Task The_catalog_and_the_permission_check_work_with_the_denials()
    {
        var policy = new Policy { DenyTables = Server.DeniedTables, DenyColumns = Server.DeniedColumns };
        var report = await new PostgresPreflight(db.DenyReader, policy).CheckAsync(default);
        Assert.True(report.Safe, report.Text);
        Assert.DoesNotContain("still read", report.Text);
        Assert.DoesNotContain("could not", report.Text);

        var catalog = await PostgresCatalog.LoadAsync(db.DenyReader, default);
        // Columns stay listed in full, so positions given to the masker do not move.
        Assert.Equal(["id", "name", "secret", "Odd \"' col", "copy", "shout", "safe"], catalog.Find(T("dn_cust"))!.Columns);
        Assert.NotNull(catalog.Find(T("dn_vname")));
        foreach (var name in new[] { "dn_pay", "dn_vpay", "dn_vsecret", "dn_vstar", "dn_vrow" })
            Assert.Contains(catalog.Excluded, e => e.Name.Equals(T(name)) && e.Reason.Contains("no SELECT permission"));

        var result = await new PostgresQueryRunner(db.DenyReader).RunAsync("SELECT id, name FROM public.dn_cust", policy, default);
        Assert.Single(result.Rows);
        var failed = await Assert.ThrowsAsync<QueryFailedException>(() =>
            new PostgresQueryRunner(db.DenyReader).RunAsync("SELECT * FROM public.dn_cust", policy, default));
        Assert.Contains("name the columns", failed.Message);

        // The script for the other login did not deny these, so its check must say so.
        var missing = await new PostgresPreflight(db.Reader, policy).CheckAsync(default);
        Assert.Contains("can still read public.dn_pay", missing.Text);
        Assert.Contains("can still read public.dn_cust.secret", missing.Text);
    }

    [LiveFact]
    public async Task Running_the_script_again_follows_the_policy_both_ways()
    {
        var login = db.Login + "_again";
        try
        {
            await db.Script(login, ["public"], [T("salhdr")], []);
            Assert.Equal("42501", await State(db.As(login), "SELECT netamt FROM salhdr"));
            Assert.Equal("42501", await State(db.As(login), "SELECT netamt FROM vw_pay"));
            await db.Script(login, ["public"], [], []);
            Assert.Equal("ok", await State(db.As(login), "SELECT netamt FROM vw_pay"));
            await db.Script(login, ["public"], [], [new(T("salhdr"), "netamt")]);
            Assert.Equal("42501", await State(db.As(login), "SELECT netamt FROM salhdr"));
            Assert.Equal("ok", await State(db.As(login), "SELECT docno FROM salhdr"));
        }
        finally { await Drop(login); }
    }

    [LiveFact]
    public async Task A_bad_name_a_PUBLIC_grant_or_the_placeholder_password_grants_nothing()
    {
        var login = db.Login + "_typo";
        try
        {
            foreach (var (schemas, tables, columns, expected) in new (string[], TableName[], ColumnName[], string)[]
            {
                (["public"], [T("nosuch")], [], "not found"),
                (["public"], [], [new(T("empmst01"), "nosuch")], "not found"),
                (["nosuch"], [], [], "schema not found"),
            })
            {
                var error = await Assert.ThrowsAsync<PostgresException>(() => db.Script(login, schemas, tables, columns));
                Assert.Contains(expected, error.MessageText);
            }

            await db.Admin("GRANT SELECT ON salhdr TO PUBLIC");
            try
            {
                var error = await Assert.ThrowsAsync<PostgresException>(() =>
                    db.Script(login, ["public"], [T("salhdr")], []));
                Assert.Contains("would still read denied data", error.MessageText);
            }
            finally { await db.Admin("REVOKE SELECT ON salhdr FROM PUBLIC"); }

            var unchanged = await Assert.ThrowsAsync<PostgresException>(() =>
                db.Admin(PostgresLoginScript.For(db.Database, login)));
            Assert.Contains("replace CHANGE_ME", unchanged.MessageText);
            Assert.Equal(0L, await db.Scalar($"SELECT count(*) FROM pg_roles WHERE rolname = '{login}'"));
        }
        finally { await Drop(login); }
    }

    // Virtual generated columns arrived in PostgreSQL 18; on older servers there is nothing to test.
    [LiveFact]
    public async Task A_virtual_generated_column_over_a_denied_column_is_denied()
    {
        if (int.Parse((string)(await db.Scalar("SHOW server_version_num"))!) < 180000) return;

        var login = db.Login + "_virtual";
        await db.Admin("CREATE TABLE virt (id int, secret text, shown text GENERATED ALWAYS AS (secret) VIRTUAL)");
        try
        {
            await db.Script(login, ["public"], [], [new(T("virt"), "secret")]);
            Assert.Equal("42501", await State(db.As(login), "SELECT shown FROM virt"));
            Assert.Equal("ok", await State(db.As(login), "SELECT id FROM virt"));
            var computed = (await PostgresCatalog.LoadAsync(db.As(login), default)).Find(T("virt"))!.Computed.Single();
            Assert.Equal(["secret"], computed.Reads);
            Assert.True(computed.PlainCopy);
        }
        finally
        {
            await Drop(login);
            await db.Admin("DROP TABLE virt");
        }
    }

    private async Task Drop(string login)
    {
        if ((long)(await db.Scalar($"SELECT count(*) FROM pg_roles WHERE rolname = '{login}'"))! == 0) return;
        await db.Admin($"DROP OWNED BY {login}; DROP ROLE {login}");
    }
}
