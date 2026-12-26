using Docent.Core;
using Docent.Gate;

namespace Docent.SqlServer.Tests;

[Collection("sql")]
public sealed class LeakFixTests(ErpDatabase db) : IAsyncLifetime
{
    private static ColumnName C(string column) => new(new("dbo", "LK"), column);

    private static readonly Policy Policy = new()
    {
        MaskColumns = [C("Phone"), C("Bin")],
        TextColumns = [C("Notes")],
        AllowGroupByMasked = true,
    };

    public async Task InitializeAsync()
    {
        if (string.IsNullOrEmpty(Live.Sa)) return;
        await db.Sa("CREATE TABLE dbo.LK (Id int PRIMARY KEY, Notes nvarchar(40), Phone varchar(200), Bin varbinary(8), Plain int)");
        await db.Sa("INSERT dbo.LK VALUES (1, N'9876543210', 'zz', 0x41424344, 1), (2, N'ok', 'aa', 0x45464748, 2), (3, N'ok', 'mm', NULL, 3)");
    }

    public async Task DisposeAsync()
    {
        if (string.IsNullOrEmpty(Live.Sa)) return;
        await db.Sa("DROP TABLE dbo.LK");
    }

    private Task<SqlServerCatalog> Load() => SqlServerCatalog.LoadAsync(db.ReaderConnection, default);

    [LiveTheory]
    [InlineData("SELECT Notes FROM dbo.LK WHERE Id = 1 UNION ALL SELECT CAST(NULL AS bigint)")]
    [InlineData("SELECT Bin FROM dbo.LK UNION ALL SELECT Notes FROM dbo.LK")]
    [InlineData("SELECT Phone FROM dbo.LK UNION ALL SELECT Plain FROM dbo.LK")]
    public async Task A_union_that_converts_a_protected_value_is_refused(string sql) =>
        Assert.Contains("UNION ALL", new QueryGate().Check(sql, Policy, await Load()).Reason);

    [LiveFact]
    public async Task A_union_of_text_types_runs_masked()
    {
        var (_, rows) = await Ask("SELECT Notes FROM dbo.LK WHERE Id = 1 UNION ALL SELECT Phone FROM dbo.LK UNION ALL SELECT 'end'", await Load(),
            Policy with { AllowGroupByMasked = false });
        Assert.DoesNotContain("9876543210", string.Join('|', rows.SelectMany(r => r)));
        Assert.Equal(5, rows.Count);
    }

    [LiveTheory]
    [InlineData("CREATE INDEX LK_IX ON dbo.LK (Phone)")]
    [InlineData("CREATE INDEX LK_IX ON dbo.LK (Plain, Notes)")]
    public async Task An_index_on_a_protected_column_is_seen_by_the_reader_and_refused(string index)
    {
        var before = await Load();
        const string sql = "SELECT Id FROM dbo.LK";
        Assert.True(new QueryGate().Check(sql, Policy, before).Allowed);

        await db.Sa(index);

        // Made while serving: the old snapshot is no longer current. After a restart the table is refused.
        Assert.False(await before.IsCurrentAsync([new("dbo", "LK")], default));
        var after = await Load();
        Assert.Contains("index", new QueryGate().Check(sql, Policy, after).Reason);
        Assert.True(await after.IsCurrentAsync([new("dbo", "LK")], default));
    }

    // The server orders rows that tie on Id by comparing the hidden value with the typed one.
    [LiveFact]
    public async Task Ties_in_a_union_do_not_compare_a_hidden_value_with_a_typed_one()
    {
        const string sql = "SELECT Id, Phone FROM dbo.LK UNION ALL SELECT Id, 'M' FROM dbo.LK ORDER BY Id";
        var policy = Policy with { AllowGroupByMasked = false };
        var catalog = await Load();

        async Task<string> Order(string hidden)
        {
            await db.Sa($"UPDATE dbo.LK SET Phone = '{hidden}'");
            var (_, rows) = await Ask(sql, catalog, policy);
            return string.Join('|', rows.Select(r => $"{r[0]}:{((string)r[1]!).Length}"));
        }

        Assert.Equal(await Order("0000000000"), await Order("zzzzzzzzzz"));
    }

    [LiveFact]
    public async Task Grouped_masked_rows_come_in_the_order_of_their_labels()
    {
        var (_, rows) = await Ask("SELECT Phone, COUNT(*) FROM dbo.LK GROUP BY Phone", await Load());
        var labels = rows.Select(r => (string)r[0]!).ToList();
        Assert.Equal(labels.Order(StringComparer.Ordinal), labels);
        Assert.Equal(3, labels.Count);
    }

    [LiveTheory]
    [InlineData(2)]
    [InlineData(200)]
    public async Task Where_the_result_is_cut_does_not_depend_on_how_long_masked_values_are(int length)
    {
        await db.Sa($"UPDATE dbo.LK SET Phone = REPLICATE('5', {length})");
        // Three values at 32 each, and 5 for the column name.
        var policy = Policy with { MaxChars = 105, FixedCostColumns = [0] };

        var result = await new SqlServerQueryRunner(db.ReaderConnection).RunAsync("SELECT Phone FROM dbo.LK", policy, default);

        Assert.Equal(3, result.Rows.Count);
        Assert.False(result.Truncated);
    }

    private async Task<(GateDecision, IReadOnlyList<IReadOnlyList<object?>>)> Ask(string sql, SqlServerCatalog catalog, Policy? with = null)
    {
        var policy = with ?? Policy;
        var decision = new QueryGate().Check(sql, policy, catalog);
        Assert.True(decision.Allowed, decision.Reason);
        var raw = await new SqlServerQueryRunner(db.ReaderConnection).RunAsync(sql, Policy, default);
        var result = new ResultMasker().Mask(raw, [.. decision.Masked, .. decision.FreeText], Policy);
        if (decision.SortTies is { } ties) result = RowOrder.ByShownValue(result, ties);
        return (decision, result.Rows);
    }
}
