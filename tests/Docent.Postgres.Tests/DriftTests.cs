using Docent.Core;
using Docent.Gate;
using Docent.Postgres.Gate;

namespace Docent.Postgres.Tests;

/// <summary>Tables and views changed while Docent runs. Each case first shows what would leak.</summary>
[Collection("pg")]
public sealed class DriftTests(Server db) : IAsyncLifetime
{
    private const string Canary = "CANARYPAN77";

    private static readonly Policy Policy = new() { MaskColumns = [new(new("public", "dt_emp"), "pan")] };

    public async Task InitializeAsync()
    {
        if (string.IsNullOrEmpty(Live.Admin)) return;
        await db.Admin($"""
            CREATE TABLE dt_emp (id int, note varchar(20), pan varchar(20));
            INSERT INTO dt_emp VALUES (1, 'ok', '{Canary}');
            CREATE TABLE dt_other (id int);
            CREATE VIEW dt_inner AS SELECT id, note AS shown FROM dt_emp;
            CREATE VIEW dt_outer AS SELECT id, shown FROM dt_inner;
            GRANT SELECT ON dt_emp, dt_other, dt_inner, dt_outer TO {db.Login};
            """);
    }

    public async Task DisposeAsync()
    {
        if (string.IsNullOrEmpty(Live.Admin)) return;
        await db.Admin("DROP VIEW IF EXISTS dt_outer, dt_inner; DROP TABLE dt_emp, dt_other");
    }

    private const string DropAndAdd = "DROP VIEW dt_outer, dt_inner; ALTER TABLE dt_emp DROP COLUMN note; ALTER TABLE dt_emp ADD extra varchar(20)";

    [LiveTheory]
    // The confirmed leak: same count, so the masked ordinal now holds another column.
    [InlineData("SELECT * FROM public.dt_emp", DropAndAdd)]
    // The result takes its names from the first part, so they do not change.
    [InlineData("SELECT id, '', pan FROM public.dt_emp WHERE id < 0 UNION ALL SELECT * FROM public.dt_emp", DropAndAdd)]
    // Column aliases hide the names altogether.
    [InlineData("SELECT b FROM (SELECT * FROM public.dt_emp) d(a, b, c)", DropAndAdd)]
    // A view in between now returns the masked column under the old name.
    [InlineData("SELECT id, shown FROM public.dt_outer",
        "CREATE OR REPLACE VIEW dt_inner AS SELECT id, pan AS shown FROM dt_emp")]
    // Two columns trade names.
    [InlineData("SELECT note FROM public.dt_emp",
        "ALTER TABLE dt_emp RENAME note TO tmp; ALTER TABLE dt_emp RENAME pan TO note; ALTER TABLE dt_emp RENAME tmp TO pan")]
    public async Task A_change_that_would_show_a_masked_value_is_noticed(string sql, string change)
    {
        var catalog = await PostgresCatalog.LoadAsync(db.Reader, default);
        var decision = new PostgresQueryGate().Check(sql, Policy, catalog);
        Assert.True(decision.Allowed, decision.Reason);
        Assert.True(await catalog.IsCurrentAsync(decision.Tables, default));

        await db.Admin(change);

        var raw = await new PostgresQueryRunner(db.Reader).RunAsync(sql, Policy, default);
        var result = new ResultMasker().Mask(raw, decision.Masked, Policy);
        Assert.Contains(Canary, string.Join('|', result.Rows.SelectMany(r => r)));
        Assert.False(await catalog.IsCurrentAsync(decision.Tables, default));
    }

    [LiveFact]
    public async Task Other_changes_do_not_stop_a_query()
    {
        var catalog = await PostgresCatalog.LoadAsync(db.Reader, default);
        var decision = new PostgresQueryGate().Check("SELECT * FROM public.dt_emp", Policy, catalog);

        await db.Admin("ALTER TABLE dt_other ADD extra int; CREATE INDEX dt_ix ON dt_emp (id); "
            + "INSERT INTO dt_emp (id) VALUES (2); ANALYZE dt_emp");

        Assert.True(await catalog.IsCurrentAsync(decision.Tables, default));
    }

    [LiveFact]
    public async Task Every_object_in_the_catalog_is_current_when_nothing_changed()
    {
        var catalog = await PostgresCatalog.LoadAsync(db.Reader, default);

        foreach (var o in catalog.All)
            Assert.True(await catalog.IsCurrentAsync([o.Name], default), o.Name.ToString());
        Assert.True(await catalog.IsCurrentAsync([.. catalog.All.Select(o => o.Name)], default));
    }
}
