using Docent.Core;
using Docent.Postgres.Gate;

namespace Docent.Postgres.Tests;

[Collection("pg")]
public sealed class LeakFixTests(Server db) : IAsyncLifetime
{
    private static ColumnName C(string column) => new(new("public", "lk"), column);

    private static readonly Policy Policy = new() { MaskColumns = [C("pan"), C("bin")], TextColumns = [C("notes")] };

    public async Task InitializeAsync()
    {
        if (string.IsNullOrEmpty(Live.Admin)) return;
        // Stored in the reverse of pan order, and wide enough that the planner would rather read the index.
        await db.Admin($"""
            CREATE TABLE lk (id int, pan text, notes text, bin bytea, pad text);
            INSERT INTO lk SELECT g, 'P' || lpad((5000 - g)::text, 5, '0'), '9876543210', '\x41'::bytea, repeat('x', 500)
                FROM generate_series(1, 5000) g;
            CREATE INDEX lk_pan ON lk (pan) INCLUDE (id);
            GRANT SELECT ON lk TO {db.Login};
            """);
        await db.Admin("VACUUM ANALYZE lk");
    }

    public async Task DisposeAsync()
    {
        if (string.IsNullOrEmpty(Live.Admin)) return;
        await db.Admin("DROP TABLE lk");
    }

    private async Task<List<int>> Ids(Policy policy)
    {
        var result = await new PostgresQueryRunner(db.Reader).RunAsync("SELECT id FROM public.lk", policy, default);
        return [.. result.Rows.Select(r => (int)r[0]!)];
    }

    [LiveFact]
    public async Task Rows_come_in_storage_order_not_in_the_order_of_a_protected_index()
    {
        // With the protection off the planner reads the index, and the ids rank the hidden values.
        Assert.Equal(5000, (await Ids(Policy with { AllowIndexOrderLeak = true }))[0]);
        Assert.Equal(1, (await Ids(Policy))[0]);
    }

    [LiveFact]
    public async Task A_table_clustered_on_a_protected_column_is_refused()
    {
        await db.Admin("CLUSTER lk USING lk_pan");
        var catalog = await PostgresCatalog.LoadAsync(db.Reader, default);

        var decision = new PostgresQueryGate().Check("SELECT id FROM public.lk", Policy, catalog);

        Assert.Contains("order", decision.Reason);
        Assert.True(await catalog.IsCurrentAsync([new("public", "lk")], default));
    }

    // PostgreSQL does not convert between kinds of type in a UNION: it refuses before reading a row.
    [LiveTheory]
    [InlineData("SELECT notes FROM public.lk UNION ALL SELECT CAST(NULL AS bigint)")]
    [InlineData("SELECT bin FROM public.lk UNION ALL SELECT pan FROM public.lk")]
    [InlineData("SELECT pan FROM public.lk WHERE false UNION ALL SELECT 1")]
    public async Task A_union_cannot_convert_a_protected_value(string sql)
    {
        var failure = await Assert.ThrowsAsync<QueryFailedException>(
            () => new PostgresQueryRunner(db.Reader).RunAsync(sql, Policy, default));
        Assert.Contains("42804", failure.Message);
    }
}
