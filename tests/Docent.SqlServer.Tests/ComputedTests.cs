using Docent.Core;
using Docent.Gate;

namespace Docent.SqlServer.Tests;

/// <summary>A computed column is a second way to read the columns in its expression.</summary>
[Collection("sql")]
public sealed class ComputedTests(ErpDatabase db)
{
    private const string Canary = "CANARYSECRET";

    private static ColumnName C(string table, string column) => new(new TableName("dbo", table), column);

    private static Policy Rule(string kind, string table) => kind switch
    {
        "deny" => new Policy { DenyColumns = [C(table, "Secret")] },
        "mask" => new Policy { MaskColumns = [C(table, "Secret")] },
        _ => new Policy { TextColumns = [C(table, "Secret")] },
    };

    private async Task<(GateDecision Decision, string Text)> Ask(string sql, Policy policy)
    {
        var catalog = await SqlServerCatalog.LoadAsync(db.ReaderConnection, default);
        var decision = new QueryGate().Check(sql, policy, catalog);
        if (!decision.Allowed) return (decision, decision.Reason!);
        var raw = await new SqlServerQueryRunner(db.ReaderConnection).RunAsync(sql, policy, default);
        var result = new ResultMasker().Mask(raw, decision.Masked, policy);
        return (decision, string.Join("|", result.Rows.SelectMany(r => r)));
    }

    private async Task With(Func<Task> test)
    {
        try
        {
            foreach (var sql in new[]
            {
                """
                CREATE TABLE dbo.ZZ (Id int, Secret varchar(20),
                    Copy AS UPPER(Secret),
                    Kept AS (Secret + '') PERSISTED,
                    Bare AS (Secret),
                    ViaFn AS dbo.FN_UPPER(Secret),
                    Cased AS LOWER(SECRET),
                    Safe AS Id + 1)
                """,
                $"INSERT dbo.ZZ (Id, Secret) VALUES (1, '{Canary}')",
                "CREATE VIEW dbo.VW_ZZ AS SELECT Id, Copy, Kept, ViaFn FROM dbo.ZZ",
                "CREATE VIEW dbo.VW_ZZSTAR AS SELECT * FROM dbo.ZZ",
                "CREATE VIEW dbo.VW_ZZTOP AS SELECT Copy AS Renamed FROM dbo.VW_ZZ",
                "CREATE SYNONYM dbo.SYN_ZZ FOR dbo.ZZ",
            })
                await db.Sa(sql);
            await test();
        }
        finally
        {
            foreach (var sql in new[]
            {
                "DROP SYNONYM dbo.SYN_ZZ", "DROP VIEW dbo.VW_ZZTOP", "DROP VIEW dbo.VW_ZZSTAR",
                "DROP VIEW dbo.VW_ZZ", "DROP TABLE dbo.ZZ",
            })
                try { await db.Sa(sql); }
                catch (Microsoft.Data.SqlClient.SqlException) { }
        }
    }

    [LiveTheory]
    [InlineData("deny")]
    [InlineData("mask")]
    [InlineData("text")]
    public Task A_computed_column_cannot_carry_a_ruled_value_out(string kind) => With(async () =>
    {
        var leaks = new List<string>();
        foreach (var sql in new[]
        {
            "SELECT Copy FROM dbo.ZZ",
            "SELECT Kept FROM dbo.ZZ",
            "SELECT Bare FROM dbo.ZZ",
            "SELECT ViaFn FROM dbo.ZZ",
            "SELECT Cased FROM dbo.ZZ",
            "SELECT * FROM dbo.ZZ",
            "SELECT z.* FROM dbo.ZZ z",
            "SELECT LEFT(Copy, 20) AS a FROM dbo.ZZ",
            "SELECT Id FROM dbo.ZZ WHERE Copy LIKE 'C%'",
            "SELECT x FROM (SELECT Kept AS x FROM dbo.ZZ) t",
            "WITH c AS (SELECT Copy FROM dbo.ZZ) SELECT Copy FROM c",
            "SELECT Copy FROM dbo.VW_ZZ",
            "SELECT Kept FROM dbo.VW_ZZ",
            "SELECT * FROM dbo.VW_ZZ",
            "SELECT * FROM dbo.VW_ZZSTAR",
            "SELECT Renamed FROM dbo.VW_ZZTOP",
            "SELECT Copy FROM dbo.SYN_ZZ",
            "SELECT * FROM dbo.SYN_ZZ",
        })
        {
            var (decision, text) = await Ask(sql, Rule(kind, "ZZ"));
            // A filter returns no value, so it must be refused outright.
            var filter = sql.Contains("WHERE") && decision.Allowed;
            // A free-text column comes back as it is, so a plain copy of one does too.
            var asSource = kind == "text" && sql == "SELECT Bare FROM dbo.ZZ";
            if (filter || (!asSource && text.Contains(Canary, StringComparison.OrdinalIgnoreCase))) leaks.Add(sql);
        }
        Assert.Empty(leaks);
    });

    [LiveFact]
    public Task A_rule_on_a_synonym_reaches_the_computed_columns_behind_it() => With(async () =>
    {
        await db.Sa("DROP VIEW dbo.VW_ZZSTAR"); // a view of the same shape stops rules carrying over
        foreach (var sql in new[] { "SELECT Copy FROM dbo.SYN_ZZ", "SELECT * FROM dbo.SYN_ZZ" })
            Assert.DoesNotContain(Canary, (await Ask(sql, Rule("mask", "SYN_ZZ"))).Text, StringComparison.OrdinalIgnoreCase);
    });

    [LiveFact]
    public Task Computed_columns_that_read_nothing_ruled_stay_usable() => With(async () =>
    {
        foreach (var kind in new[] { "deny", "mask", "text" })
        {
            var (decision, text) = await Ask("SELECT Id, Safe FROM dbo.ZZ WHERE Safe > 1", Rule(kind, "ZZ"));
            Assert.True(decision.Allowed, text);
            Assert.Equal("1|2", text);
        }
        var bare = await Ask("SELECT Bare FROM dbo.ZZ", Rule("mask", "ZZ"));
        Assert.True(bare.Decision.Allowed, bare.Text);
        Assert.Single(bare.Decision.Masked);
        // With no rule nothing changes.
        Assert.Equal(Canary, (await Ask("SELECT Copy FROM dbo.ZZ", new Policy())).Text);
    });

    [LiveFact]
    public async Task A_table_whose_computed_column_reads_it_through_a_function_is_left_out()
    {
        try
        {
            await db.Sa("CREATE TABLE dbo.SELFT (Id int, Secret varchar(20))");
            await db.Sa("CREATE FUNCTION dbo.FN_SELF (@i int) RETURNS varchar(20) AS "
                        + "BEGIN RETURN (SELECT TOP 1 Secret FROM dbo.SELFT WHERE Id = @i) END");
            await db.Sa("ALTER TABLE dbo.SELFT ADD Copy AS dbo.FN_SELF(Id)");
            var catalog = await SqlServerCatalog.LoadAsync(db.ReaderConnection, default);
            Assert.Null(catalog.Find(new TableName("dbo", "SELFT")));
        }
        finally
        {
            foreach (var sql in new[]
            {
                "ALTER TABLE dbo.SELFT DROP COLUMN Copy", "DROP FUNCTION dbo.FN_SELF", "DROP TABLE dbo.SELFT",
            })
                try { await db.Sa(sql); }
                catch (Microsoft.Data.SqlClient.SqlException) { }
        }
    }
}
