using Docent.Core;
using Docent.Gate;

namespace Docent.SqlServer.Tests;

/// <summary>Gate, catalog, runner and masker together against the real server.</summary>
[Collection("sql")]
public sealed class LeakTests(ErpDatabase db)
{
    private const string Canary = "CANARYSECRET";

    private static ColumnName C(string table, string column) => new(new TableName("dbo", table), column);

    /// <summary>The text of everything the AI would get back, or the rejection.</summary>
    private async Task<(GateDecision Decision, string Text)> Ask(string sql, Policy policy)
    {
        var catalog = await SqlServerCatalog.LoadAsync(db.ReaderConnection, default);
        var decision = new QueryGate().Check(sql, policy, catalog);
        if (!decision.Allowed) return (decision, decision.Reason!);
        var raw = await new SqlServerQueryRunner(db.ReaderConnection).RunAsync(sql, policy, default);
        var result = new ResultMasker().Mask(raw, decision.Masked, policy);
        return (decision, string.Join("|", result.Rows.SelectMany(r => r)));
    }

    private async Task With(string[] setup, string[] cleanup, Func<Task> test)
    {
        try
        {
            foreach (var sql in setup) await db.Sa(sql.Replace("{u}", $"[{db.Login}]"));
            await test();
        }
        finally
        {
            foreach (var sql in cleanup)
                try { await db.Sa(sql); }
                catch (Microsoft.Data.SqlClient.SqlException) { }
        }
    }

    [LiveFact]
    public Task Hidden_columns_do_not_shift_the_masked_position() => With(
        [
            """
            CREATE TABLE dbo.HID (Id int PRIMARY KEY,
                A datetime2 GENERATED ALWAYS AS ROW START HIDDEN NOT NULL,
                B datetime2 GENERATED ALWAYS AS ROW END HIDDEN NOT NULL,
                Phone varchar(20), N1 int, N2 int, N3 int, PERIOD FOR SYSTEM_TIME (A, B))
            """,
            $"INSERT dbo.HID (Id, Phone, N1, N2, N3) VALUES (1, '{Canary}', 1, 2, 3)",
            "CREATE VIEW dbo.VW_HID AS SELECT * FROM dbo.HID",
            "CREATE SYNONYM dbo.SYN_HID FOR dbo.HID",
        ],
        ["DROP SYNONYM dbo.SYN_HID", "DROP VIEW dbo.VW_HID", "DROP TABLE dbo.HID"],
        async () =>
        {
            var policy = new Policy { MaskColumns = [C("HID", "Phone")] };
            foreach (var source in new[] { "HID", "VW_HID", "SYN_HID" })
            {
                var (decision, text) = await Ask($"SELECT * FROM dbo.{source}", policy);
                // The synonym is refused here: a view of the same shape means its column rules are not assumed.
                Assert.True(decision.Allowed || source == "SYN_HID", text);
                Assert.DoesNotContain(Canary, text);
            }
            // Not listed, so naming one is refused.
            Assert.False((await Ask("SELECT A FROM dbo.HID", policy)).Decision.Allowed);
        });

    [LiveTheory]
    [InlineData("SELECT * FROM dbo.SPARSE")]
    [InlineData("SELECT cs FROM dbo.SPARSE")]
    [InlineData("SELECT * FROM dbo.SYN_SPARSE")]
    [InlineData("SELECT cs FROM dbo.VW_SPARSE")]
    // A column the catalog merely left out would bind to the outer table here, and to SPARSE on the server.
    [InlineData("SELECT (SELECT TOP 1 Secret FROM dbo.SPARSE) FROM dbo.DECOY")]
    public Task A_column_set_cannot_carry_a_masked_value_out(string sql) => With(
        [
            "CREATE TABLE dbo.SPARSE (Id int, Secret varchar(20) SPARSE NULL, cs xml COLUMN_SET FOR ALL_SPARSE_COLUMNS, N int)",
            $"INSERT dbo.SPARSE (Id, Secret, N) VALUES (1, '{Canary}', 2)",
            "CREATE TABLE dbo.DECOY (Secret varchar(20))",
            "INSERT dbo.DECOY VALUES ('decoy')",
            "CREATE SYNONYM dbo.SYN_SPARSE FOR dbo.SPARSE",
            "CREATE VIEW dbo.VW_SPARSE AS SELECT Id, cs FROM dbo.SPARSE",
        ],
        ["DROP VIEW dbo.VW_SPARSE", "DROP SYNONYM dbo.SYN_SPARSE", "DROP TABLE dbo.DECOY", "DROP TABLE dbo.SPARSE"],
        async () =>
        {
            var (_, text) = await Ask(sql, new Policy { MaskColumns = [C("SPARSE", "Secret")] });
            Assert.DoesNotContain(Canary, text);
        });

    [LiveFact]
    public Task Listed_columns_are_exactly_what_star_returns() => With(
        [
            "CREATE TABLE dbo.G_NODE (Id int) AS NODE",
            "CREATE TABLE dbo.G_EDGE (W int) AS EDGE",
            "CREATE VIEW dbo.VW_NODE AS SELECT * FROM dbo.G_NODE",
            // Ledger tables exist from SQL Server 2022; older servers must not even parse the statement.
            "IF CAST(SERVERPROPERTY('ProductMajorVersion') AS int) >= 16 EXEC('CREATE TABLE dbo.LDG (Id int) WITH (LEDGER = ON (APPEND_ONLY = ON))')",
            "CREATE TABLE dbo.PLAINSPARSE (Id int, S int SPARSE NULL)",
        ],
        ["DROP VIEW dbo.VW_NODE", "DROP TABLE dbo.G_EDGE", "DROP TABLE dbo.G_NODE", "DROP TABLE IF EXISTS dbo.LDG", "DROP TABLE dbo.PLAINSPARSE"],
        async () =>
        {
            var catalog = await SqlServerCatalog.LoadAsync(db.ReaderConnection, default);
            var runner = new SqlServerQueryRunner(db.ReaderConnection);
            var version = await runner.RunAsync("SELECT CAST(SERVERPROPERTY('ProductMajorVersion') AS int)", new Policy(), default);
            string[] ledger = (int)version.Rows[0][0]! >= 16 ? ["LDG"] : [];
            foreach (var name in new[] { "G_NODE", "G_EDGE", "VW_NODE", "PLAINSPARSE" }.Concat(ledger))
                Assert.NotNull(catalog.Find(new TableName("dbo", name)));
            foreach (var o in catalog.All)
            {
                var result = await runner.RunAsync($"SELECT * FROM [{o.Name.Schema}].[{o.Name.Name}]", new Policy { MaxRows = 1 }, default);
                Assert.True(o.Columns.SequenceEqual(result.Columns),
                    $"{o.Name}: listed {string.Join(",", o.Columns)}; returned {string.Join(",", result.Columns)}");
            }
        });

    [LiveTheory]
    [InlineData("mask")]
    [InlineData("deny")]
    [InlineData("denytable")]
    public Task A_rule_on_a_view_the_login_cannot_select_still_applies_through_an_outer_view(string rule) => With(
        [
            "CREATE TABLE dbo.RAWT (Id int, Secret varchar(20))",
            $"INSERT dbo.RAWT VALUES (1, '{Canary}')",
            "CREATE VIEW dbo.VW_INNER AS SELECT Id, Secret FROM dbo.RAWT",
            "CREATE VIEW dbo.VW_OUTER AS SELECT Id, Secret AS Renamed FROM dbo.VW_INNER",
            "CREATE SYNONYM dbo.SYN_OUTER FOR dbo.VW_OUTER",
            "DENY SELECT ON dbo.VW_INNER TO {u}",
        ],
        ["DROP SYNONYM dbo.SYN_OUTER", "DROP VIEW dbo.VW_OUTER", "DROP VIEW dbo.VW_INNER", "DROP TABLE dbo.RAWT"],
        async () =>
        {
            var policy = rule switch
            {
                "mask" => new Policy { MaskColumns = [C("VW_INNER", "Secret")] },
                "deny" => new Policy { DenyColumns = [C("VW_INNER", "Secret")] },
                _ => new Policy { DenyTables = [new TableName("dbo", "VW_INNER")] },
            };
            foreach (var sql in new[] { "SELECT * FROM dbo.VW_OUTER", "SELECT Renamed FROM dbo.SYN_OUTER" })
                Assert.DoesNotContain(Canary, (await Ask(sql, policy)).Text);
        });

    [LiveFact]
    public Task A_rule_on_a_synonym_the_login_cannot_select_still_applies_through_a_view() => With(
        [
            "CREATE TABLE dbo.RAWS (Id int, Secret varchar(20))",
            $"INSERT dbo.RAWS VALUES (1, '{Canary}')",
            "CREATE SYNONYM dbo.SYN_INNER FOR dbo.RAWS",
            "CREATE VIEW dbo.VW_OVERSYN AS SELECT Id, Secret FROM dbo.SYN_INNER",
            "DENY SELECT ON dbo.SYN_INNER TO {u}",
        ],
        ["DROP VIEW dbo.VW_OVERSYN", "DROP SYNONYM dbo.SYN_INNER", "DROP TABLE dbo.RAWS"],
        async () =>
        {
            var policy = new Policy { MaskColumns = [C("SYN_INNER", "Secret")] };
            Assert.DoesNotContain(Canary, (await Ask("SELECT Secret FROM dbo.VW_OVERSYN", policy)).Text);
        });

    [LiveTheory]
    [InlineData("SELECT t.Id, o.name FROM dbo.EMPMST01 t CROSS JOIN sysobjects o")]
    [InlineData("SELECT t.Id, o.name FROM dbo.SALT t CROSS JOIN sysobjects o")]
    [InlineData("SELECT t.Id, o.name FROM dbo.SALT t CROSS JOIN dbo.sysobjects o")]
    [InlineData("SELECT t.Id, (SELECT COUNT(*) FROM syscolumns) AS n FROM dbo.SALT t")]
    [InlineData("SELECT t.Id FROM dbo.SALT t WHERE EXISTS (SELECT 1 FROM sysusers)")]
    [InlineData("SELECT t.Id, x.attribute FROM dbo.SALT t CROSS APPLY sys.dm_exec_plan_attributes(0x00) x")]
    public Task A_view_that_reads_a_system_view_by_any_name_is_left_out(string body) => With(
        ["CREATE TABLE dbo.SALT (Id int)", $"CREATE VIEW dbo.VW_COMPAT AS {body.Replace("dbo.EMPMST01 t", "dbo.SALT t")}"],
        ["DROP VIEW dbo.VW_COMPAT", "DROP TABLE dbo.SALT"],
        async () =>
        {
            var catalog = await SqlServerCatalog.LoadAsync(db.ReaderConnection, default);
            Assert.Null(catalog.Find(new TableName("dbo", "VW_COMPAT")));
        });

    [LiveFact]
    public Task A_function_that_reads_system_views_taints_the_view_using_it() => With(
        [
            "CREATE TABLE dbo.SALF (Id int)",
            "CREATE FUNCTION dbo.FN_SYS () RETURNS int AS BEGIN RETURN (SELECT COUNT(*) FROM sysobjects) END",
            "CREATE VIEW dbo.VW_FNSYS AS SELECT Id, dbo.FN_SYS() AS n FROM dbo.SALF",
        ],
        ["DROP VIEW dbo.VW_FNSYS", "DROP FUNCTION dbo.FN_SYS", "DROP TABLE dbo.SALF"],
        async () =>
        {
            var catalog = await SqlServerCatalog.LoadAsync(db.ReaderConnection, default);
            Assert.Null(catalog.Find(new TableName("dbo", "VW_FNSYS")));
        });
}
