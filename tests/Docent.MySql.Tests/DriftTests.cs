using Docent.Core;
using Docent.Gate;
using Docent.MySql.Gate;

namespace Docent.MySql.Tests;

/// <summary>Tables and views changed while Docent runs. Each case first shows what would leak.</summary>
[Collection("mysql")]
public sealed class DriftTests(ErpDatabase db) : IAsyncLifetime
{
    private const string Canary = "CANARYPAN77";

    private Policy Policy => new() { MaskColumns = [new(db.T("dt_emp"), "pan")] };

    public async Task InitializeAsync()
    {
        if (string.IsNullOrEmpty(Live.Admin)) return;
        await db.Sa("CREATE TABLE dt_emp (id int, note varchar(20), pan varchar(20))");
        await db.Sa($"INSERT INTO dt_emp VALUES (1, 'ok', '{Canary}')");
        await db.Sa("CREATE TABLE dt_other (id int)");
        await db.Sa("CREATE VIEW dt_inner AS SELECT id, note AS shown FROM dt_emp");
        await db.Sa("CREATE VIEW dt_outer AS SELECT id, shown FROM dt_inner");
        foreach (var name in new[] { "dt_emp", "dt_other", "dt_inner", "dt_outer" })
            await db.Sa($"GRANT SELECT, SHOW VIEW ON `{name}` TO '{db.Login}'@'%'");
    }

    public async Task DisposeAsync()
    {
        if (string.IsNullOrEmpty(Live.Admin)) return;
        await db.Sa("DROP VIEW IF EXISTS dt_outer, dt_inner");
        await db.Sa("DROP TABLE IF EXISTS dt_emp, dt_other");
        foreach (var name in new[] { "dt_emp", "dt_other", "dt_inner", "dt_outer" })
            await db.Sa($"REVOKE ALL ON `{name}` FROM '{db.Login}'@'%'");
    }

    private string Named(string sql) => sql.Replace("dt_", $"{db.Database}.dt_");

    private async Task Change(string statements)
    {
        foreach (var sql in statements.Split("; ")) await db.Sa(sql);
    }

    [LiveTheory]
    // A view in between now returns the masked column under the old name.
    [InlineData("SELECT id, shown FROM dt_outer", "ALTER VIEW dt_inner AS SELECT id, pan AS shown FROM dt_emp")]
    // Two columns trade names.
    [InlineData("SELECT note FROM dt_emp",
        "ALTER TABLE dt_emp RENAME COLUMN note TO tmp; ALTER TABLE dt_emp RENAME COLUMN pan TO note; ALTER TABLE dt_emp RENAME COLUMN tmp TO pan")]
    public async Task A_change_that_would_show_a_masked_value_is_noticed(string sql, string change)
    {
        sql = Named(sql);
        var catalog = await MySqlCatalog.LoadAsync(db.ReaderConnection, default);
        var decision = new MySqlQueryGate().Check(sql, Policy, catalog);
        Assert.True(decision.Allowed, decision.Reason);
        Assert.True(await catalog.IsCurrentAsync(decision.Tables, default));

        await Change(change);

        var raw = await new MySqlQueryRunner(db.ReaderConnection).RunAsync(sql, Policy, default);
        var result = new ResultMasker().Mask(raw, decision.Masked, Policy);
        Assert.Contains(Canary, string.Join('|', result.Rows.SelectMany(r => r)));
        Assert.False(await catalog.IsCurrentAsync(decision.Tables, default));
    }

    // Masks are by position, so * over a masked column could show it once columns change. The check refuses that *
    // altogether, which SQL Server and PostgreSQL do not.
    [LiveTheory]
    [InlineData("SELECT * FROM dt_emp")]
    [InlineData("SELECT id, '', pan FROM dt_emp WHERE id < 0 UNION ALL SELECT * FROM dt_emp")]
    [InlineData("SELECT b FROM (SELECT * FROM dt_emp) d(a, b, c)")]
    public async Task A_star_that_reaches_a_masked_column_is_refused(string sql)
    {
        var catalog = await MySqlCatalog.LoadAsync(db.ReaderConnection, default);
        Assert.Contains("instead of *", new MySqlQueryGate().Check(Named(sql), Policy, catalog).Reason);
    }

    // With nothing masked to move, a changed table is still noticed.
    [LiveFact]
    public async Task A_dropped_and_added_column_is_noticed()
    {
        var catalog = await MySqlCatalog.LoadAsync(db.ReaderConnection, default);
        await db.Sa("ALTER TABLE dt_emp DROP COLUMN note");
        await db.Sa("ALTER TABLE dt_emp ADD extra varchar(20)");
        Assert.False(await catalog.IsCurrentAsync([db.T("dt_emp")], default));
    }

    [LiveTheory]
    [InlineData("CREATE INDEX dt_ix ON dt_emp (pan)")]
    [InlineData("CREATE INDEX dt_ix ON dt_emp ((upper(pan)))")]
    [InlineData("ALTER TABLE dt_emp ADD PRIMARY KEY (pan)")]
    [InlineData("ALTER TABLE dt_emp PARTITION BY KEY (pan) PARTITIONS 4")]
    public async Task A_new_order_of_the_rows_is_noticed_and_refused_after_a_reload(string change)
    {
        var sql = Named("SELECT id FROM dt_emp");
        var catalog = await MySqlCatalog.LoadAsync(db.ReaderConnection, default);
        var decision = new MySqlQueryGate().Check(sql, Policy, catalog);
        Assert.True(decision.Allowed, decision.Reason);

        await Change(change);

        Assert.False(await catalog.IsCurrentAsync(decision.Tables, default));
        var again = await MySqlCatalog.LoadAsync(db.ReaderConnection, default);
        Assert.Contains("order of rows", new MySqlQueryGate().Check(sql, Policy, again).Reason);
        // Over a view too.
        Assert.Contains("order of rows", new MySqlQueryGate().Check(Named("SELECT id FROM dt_outer"), Policy, again).Reason);
    }

    [LiveFact]
    public async Task Other_changes_do_not_stop_a_query()
    {
        var catalog = await MySqlCatalog.LoadAsync(db.ReaderConnection, default);
        var decision = new MySqlQueryGate().Check(Named("SELECT * FROM dt_emp"), new Policy(), catalog);

        await db.Sa("ALTER TABLE dt_other ADD extra int");
        await db.Sa("INSERT INTO dt_emp (id) VALUES (2)");
        await db.Sa("ANALYZE TABLE dt_emp");

        Assert.True(await catalog.IsCurrentAsync(decision.Tables, default));
    }

    [LiveFact]
    public async Task Every_object_in_the_catalog_is_current_when_nothing_changed()
    {
        var catalog = await MySqlCatalog.LoadAsync(db.ReaderConnection, default);

        foreach (var o in catalog.All)
            Assert.True(await catalog.IsCurrentAsync([o.Name], default), o.Name.ToString());
        Assert.True(await catalog.IsCurrentAsync([.. catalog.All.Select(o => o.Name)], default));
    }
}
