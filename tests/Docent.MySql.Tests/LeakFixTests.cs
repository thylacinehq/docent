using Docent.Core;
using Docent.Gate;
using Docent.MySql.Gate;

namespace Docent.MySql.Tests;

[Collection("mysql")]
public sealed class LeakFixTests(ErpDatabase db) : IAsyncLifetime
{
    private ColumnName C(string column) => new(db.T("lk"), column);

    private Policy Policy => new() { MaskColumns = [C("pan"), C("bin"), C("born"), C("big"), C("acct")], TextColumns = [C("notes")] };

    public async Task InitializeAsync()
    {
        if (string.IsNullOrEmpty(Live.Admin)) return;
        await db.Sa("CREATE TABLE lk (id int, pan varchar(20), notes varchar(20), bin varbinary(20), born date, "
            + "big decimal(40,0), acct bigint unsigned)");
        await db.Sa("SET SESSION sql_mode = ''; INSERT INTO lk VALUES "
            + "(1, 'ZZZZZ9999Z', '9876543210', x'CAFEBABE', '1987-06-00', 1234567890123456789012345678901234567890, 9876543210), "
            + "(2, 'AAAAA1111A', 'fine', x'00', '1990-01-02', 5, 7)");
        await db.Sa($"GRANT SELECT ON lk TO '{db.Login}'@'%'");
    }

    public async Task DisposeAsync()
    {
        if (string.IsNullOrEmpty(Live.Admin)) return;
        await db.Sa("DROP TABLE lk");
        await db.Sa($"REVOKE ALL ON lk FROM '{db.Login}'@'%'");
    }

    /// <summary>Gate, runner and masker, as the server joins them.</summary>
    private async Task<QueryResult> Ask(string sql, Policy? policy = null)
    {
        policy ??= Policy;
        var catalog = await MySqlCatalog.LoadAsync(db.ReaderConnection, default);
        var decision = new MySqlQueryGate().Check(sql, policy, catalog);
        Assert.True(decision.Allowed, decision.Reason);
        var run = policy with { FixedCostColumns = [.. decision.Masked.Select(m => m.Ordinal)] };
        var raw = await new MySqlQueryRunner(db.ReaderConnection).RunAsync(sql, run, default);
        var result = new ResultMasker().Mask(raw, [.. decision.Masked, .. decision.FreeText], policy);
        return decision.SortTies is { } ties ? RowOrder.ByShownValue(result, ties) : result;
    }

    private static string Text(QueryResult result) => string.Join('|', result.Rows.SelectMany(r => r));

    [LiveFact]
    public async Task No_MySql_type_gets_a_masked_value_past_the_masker()
    {
        var result = await Ask($"SELECT born, big, acct, bin, pan FROM {db.Database}.lk WHERE id = 1");

        // A partly zero date and a 40 digit number have no .NET form and arrive as text.
        Assert.Equal(["****", "****", "****", "****", "******999Z"], result.Rows[0]);
    }

    [LiveFact]
    public async Task Numbers_and_binary_values_are_scanned_or_hidden_when_not_masked()
    {
        var text = Text(await Ask($"SELECT acct, bin FROM {db.Database}.lk WHERE id = 1", new Policy()));
        Assert.DoesNotContain("CAFEBABE", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[binary]", text);
    }

    [LiveTheory]
    [InlineData("SELECT notes FROM {0}.lk UNION ALL SELECT CAST(NULL AS SIGNED)")]
    [InlineData("SELECT bin FROM {0}.lk UNION ALL SELECT pan FROM {0}.lk")]
    [InlineData("SELECT pan FROM {0}.lk WHERE FALSE UNION ALL SELECT 1")]
    [InlineData("SELECT born FROM {0}.lk UNION ALL SELECT 'x'")]
    public async Task A_union_that_would_convert_a_protected_value_is_refused(string sql)
    {
        var catalog = await MySqlCatalog.LoadAsync(db.ReaderConnection, default);
        var decision = new MySqlQueryGate().Check(string.Format(sql, db.Database), Policy, catalog);
        Assert.Contains("same type", decision.Reason);
    }

    [LiveFact]
    public async Task Groups_of_a_masked_column_do_not_come_in_the_order_of_their_values()
    {
        var policy = Policy with { AllowGroupByMasked = true };
        await db.Sa("INSERT INTO lk (id, pan) VALUES (3, 'MMMMM5555M'), (4, 'BBBBB2222B'), (5, 'YYYYY8888Y')");

        var sql = $"SELECT pan, COUNT(*) AS n FROM {db.Database}.lk GROUP BY pan";
        var shown = (await Ask(sql, policy)).Rows.Select(r => (string)r[0]!).ToList();

        Assert.Equal(shown.Order(StringComparer.Ordinal), shown);
    }

    [LiveFact]
    public async Task A_result_is_cut_at_the_same_row_however_long_the_masked_values_are()
    {
        await db.Sa("CREATE TABLE cut (id int, pan varchar(2000))");
        await db.Sa($"GRANT SELECT ON cut TO '{db.Login}'@'%'");
        try
        {
            var policy = new Policy { MaskColumns = [new(db.T("cut"), "pan")], MaxChars = 1000 };
            var counts = new List<int>();
            foreach (var length in new[] { 5, 1500 })
            {
                await db.Sa("DELETE FROM cut");
                await db.Sa("INSERT INTO cut WITH RECURSIVE g(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM g WHERE n < 100) "
                    + $"SELECT n, REPEAT('x', {length}) FROM g");
                var result = await Ask($"SELECT id, pan FROM {db.Database}.cut", policy);
                Assert.True(result.Truncated);
                counts.Add(result.Rows.Count);
            }
            Assert.Equal(counts[0], counts[1]);
        }
        finally
        {
            await db.Sa("DROP TABLE cut");
            await db.Sa($"REVOKE ALL ON cut FROM '{db.Login}'@'%'");
        }
    }
}
