using Docent.Core;
using Docent.Gate;

namespace Docent.SqlServer.Tests;

/// <summary>Tables, views and functions changed while Docent runs. Each case first shows what would leak.</summary>
[Collection("sql")]
public sealed class DriftTests(ErpDatabase db) : IAsyncLifetime
{
    private const string Canary = "CANARYPAN77";

    private static readonly Policy Policy = new() { MaskColumns = [new(new("dbo", "DT_EMP"), "Pan")] };

    public async Task InitializeAsync()
    {
        if (string.IsNullOrEmpty(Live.Sa)) return;
        await db.Sa("CREATE TABLE dbo.DT_EMP (Id int, Note varchar(20), Pan varchar(20))");
        await db.Sa($"INSERT dbo.DT_EMP VALUES (1, 'ok', '{Canary}')");
        await db.Sa("CREATE TABLE dbo.DT_OTHER (Id int)");
        await db.Sa("CREATE VIEW dbo.DT_STAR AS SELECT * FROM dbo.DT_EMP");
        await db.Sa("CREATE VIEW dbo.DT_INNER AS SELECT Id, Note AS Shown FROM dbo.DT_EMP");
        await db.Sa("CREATE VIEW dbo.DT_OUTER AS SELECT Id, Shown FROM dbo.DT_INNER");
        await db.Sa("CREATE FUNCTION dbo.DT_FN (@id int) RETURNS varchar(20) AS BEGIN RETURN 'ok' END");
        await db.Sa("CREATE VIEW dbo.DT_CALLS AS SELECT Id, dbo.DT_FN(Id) AS Shown FROM dbo.DT_OTHER");
        await db.Sa("INSERT dbo.DT_OTHER VALUES (1)");
    }

    public async Task DisposeAsync()
    {
        if (string.IsNullOrEmpty(Live.Sa)) return;
        await db.Sa("DROP VIEW dbo.DT_CALLS, dbo.DT_OUTER, dbo.DT_INNER, dbo.DT_STAR; DROP FUNCTION dbo.DT_FN; "
            + "DROP TABLE dbo.DT_EMP, dbo.DT_OTHER");
    }

    private const string DropAndAdd = "ALTER TABLE dbo.DT_EMP DROP COLUMN Note; ALTER TABLE dbo.DT_EMP ADD Extra varchar(20)";

    [LiveTheory]
    // The confirmed leak: same count, so the masked ordinal now holds another column.
    [InlineData("SELECT * FROM dbo.DT_EMP", DropAndAdd)]
    // The result takes its names from the first part, so they do not change.
    [InlineData("SELECT Id, '', Pan FROM dbo.DT_EMP WHERE Id < 0 UNION ALL SELECT * FROM dbo.DT_EMP",
        "ALTER TABLE dbo.DT_EMP DROP COLUMN Note; ALTER TABLE dbo.DT_EMP ADD Extra varchar(20)")]
    // Column aliases hide the names altogether.
    [InlineData("SELECT b FROM (SELECT * FROM dbo.DT_EMP) d(a, b, c)", DropAndAdd)]
    // SQL Server keeps a * view's old names over the new columns.
    [InlineData("SELECT * FROM dbo.DT_STAR", DropAndAdd)]
    // A view in between now returns the masked column under the old name.
    [InlineData("SELECT Id, Shown FROM dbo.DT_OUTER",
        "ALTER VIEW dbo.DT_INNER AS SELECT Id, Pan AS Shown FROM dbo.DT_EMP")]
    // So does a function a view calls.
    [InlineData("SELECT Id, Shown FROM dbo.DT_CALLS",
        "ALTER FUNCTION dbo.DT_FN (@id int) RETURNS varchar(20) AS BEGIN RETURN (SELECT Pan FROM dbo.DT_EMP WHERE Id = @id) END")]
    // Two columns trade names.
    [InlineData("SELECT Note FROM dbo.DT_EMP",
        "EXEC sp_rename 'dbo.DT_EMP.Note', 'Tmp', 'COLUMN'; EXEC sp_rename 'dbo.DT_EMP.Pan', 'Note', 'COLUMN'; EXEC sp_rename 'dbo.DT_EMP.Tmp', 'Pan', 'COLUMN'")]
    public async Task A_change_that_would_show_a_masked_value_is_noticed(string sql, string change)
    {
        var catalog = await SqlServerCatalog.LoadAsync(db.ReaderConnection, default);
        var decision = new QueryGate().Check(sql, Policy, catalog);
        Assert.True(decision.Allowed, decision.Reason);
        Assert.True(await catalog.IsCurrentAsync(decision.Tables, default));

        await db.Sa(change);

        Assert.Contains(Canary, await Masked(sql, decision));
        Assert.False(await catalog.IsCurrentAsync(decision.Tables, default));
    }

    [LiveFact]
    public async Task Other_changes_do_not_stop_a_query()
    {
        var catalog = await SqlServerCatalog.LoadAsync(db.ReaderConnection, default);
        var decision = new QueryGate().Check("SELECT * FROM dbo.DT_EMP", Policy, catalog);

        await db.Sa("ALTER TABLE dbo.DT_OTHER ADD Extra int");
        await db.Sa("UPDATE STATISTICS dbo.DT_EMP; INSERT dbo.DT_EMP (Id) VALUES (2)");

        Assert.True(await catalog.IsCurrentAsync(decision.Tables, default));
    }

    [LiveFact]
    public async Task Every_object_in_the_catalog_is_current_when_nothing_changed()
    {
        var catalog = await SqlServerCatalog.LoadAsync(db.ReaderConnection, default);

        foreach (var o in catalog.All)
            Assert.True(await catalog.IsCurrentAsync([o.Name, .. o.BaseTables], default), o.Name.ToString());
        Assert.True(await catalog.IsCurrentAsync([.. catalog.All.Select(o => o.Name)], default));
    }

    private async Task<string> Masked(string sql, GateDecision decision)
    {
        var raw = await new SqlServerQueryRunner(db.ReaderConnection).RunAsync(sql, Policy, default);
        var result = new ResultMasker().Mask(raw, decision.Masked, Policy);
        return string.Join('|', result.Rows.SelectMany(r => r));
    }
}
