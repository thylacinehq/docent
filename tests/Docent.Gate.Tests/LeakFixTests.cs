using Docent.Core;

namespace Docent.Gate.Tests;

public class LeakFixTests
{
    private static readonly FakeCatalog Typed = Build();

    private static FakeCatalog Build()
    {
        var c = new FakeCatalog();
        c.Table("dbo.Cust", "Id,Name,Notes,Phone,Bin,Grp");
        c.Set("dbo.Cust", o => o with { Families = ["int", "text", "text", "text", "binary", "int"] });
        c.Table("dbo.Ordered", "Id,Pan");
        c.Set("dbo.Ordered", o => o with { IndexKeys = [new(o.Name, "Pan")] });
        c.View("dbo.vw_Ordered", "Id", "CREATE VIEW dbo.vw_Ordered AS SELECT Id FROM dbo.Ordered", "dbo.Ordered");
        c.Set("dbo.vw_Ordered", o => o with { IndexKeys = [new(new("dbo", "Ordered"), "Pan")] });
        return c;
    }

    private static ColumnName Cust(string column) => new(new("dbo", "Cust"), column);

    private static readonly Policy Rules = new()
    {
        MaskColumns = [Cust("Phone"), Cust("Bin"), new(new("dbo", "Ordered"), "Pan")],
        TextColumns = [Cust("Notes")],
    };

    private static GateDecision Check(string sql, Policy? policy = null) =>
        new QueryGate().Check(sql, policy ?? Rules, Typed);

    [Theory]
    [InlineData("SELECT Notes FROM dbo.Cust UNION ALL SELECT CAST(NULL AS bigint)")]
    [InlineData("SELECT Notes FROM dbo.Cust UNION ALL SELECT Id FROM dbo.Cust")]
    [InlineData("SELECT Id FROM dbo.Cust UNION ALL SELECT Phone FROM dbo.Cust")]
    [InlineData("SELECT Phone FROM dbo.Cust UNION ALL SELECT 1")]
    [InlineData("SELECT Phone FROM dbo.Cust UNION ALL SELECT NULL")]
    [InlineData("SELECT Bin FROM dbo.Cust UNION ALL SELECT Name FROM dbo.Cust")]
    [InlineData("SELECT Bin FROM dbo.Cust UNION ALL SELECT 'x'")]
    [InlineData("SELECT Phone FROM dbo.Cust UNION ALL SELECT x FROM (SELECT NULL AS x) d")]
    [InlineData("SELECT Id FROM dbo.Cust UNION ALL SELECT Name FROM dbo.Cust UNION ALL SELECT Phone FROM dbo.Cust")]
    [InlineData("SELECT p FROM (SELECT Phone p FROM dbo.Cust UNION ALL SELECT Id FROM dbo.Cust) d")]
    public void A_union_cannot_convert_a_protected_value(string sql) => Assert.False(Check(sql).Allowed, sql);

    [Theory]
    [InlineData("SELECT Phone FROM dbo.Cust UNION ALL SELECT Name FROM dbo.Cust")]
    [InlineData("SELECT Notes FROM dbo.Cust UNION ALL SELECT 'total'")]
    [InlineData("SELECT Bin FROM dbo.Cust UNION ALL SELECT Bin FROM dbo.Cust")]
    [InlineData("SELECT Id, Phone FROM dbo.Cust UNION ALL SELECT 1, Notes FROM dbo.Cust")]
    public void A_union_of_one_type_is_allowed(string sql)
    {
        var decision = Check(sql);
        Assert.True(decision.Allowed, decision.Reason);
    }

    [Fact]
    public void Free_text_is_named_and_anything_but_text_in_it_is_redacted()
    {
        var decision = Check("SELECT Name, Notes FROM dbo.Cust");
        Assert.Empty(decision.Masked);
        var output = Assert.Single(decision.FreeText);
        Assert.Equal(1, output.Ordinal);

        var raw = new QueryResult(["Name", "Notes"], [[5L, 9876543210L], ["a", "fine"], ["b", null]], false, 1);
        var rows = new ResultMasker().Mask(raw, decision.FreeText, Rules).Rows;

        Assert.Equal("[REDACTED]", rows[0][1]);
        Assert.Equal("fine", rows[1][1]);
        Assert.Null(rows[2][1]);
    }

    [Theory]
    [InlineData("SELECT Id FROM dbo.Ordered")]
    [InlineData("SELECT COUNT(*) FROM dbo.Ordered")]
    [InlineData("SELECT Id FROM dbo.vw_Ordered")]
    [InlineData("SELECT Name FROM dbo.Cust WHERE EXISTS (SELECT 1 FROM dbo.Ordered)")]
    public void A_table_indexed_on_a_protected_column_is_refused_unless_the_operator_accepts_it(string sql)
    {
        Assert.Contains("index", Check(sql).Reason);
        var accepted = Check(sql, Rules with { AllowIndexOrderLeak = true });
        Assert.True(accepted.Allowed, accepted.Reason);
        Assert.True(Check(sql, new Policy()).Allowed);
    }

    private static readonly Policy Labels = Rules with { AllowGroupByMasked = true };

    [Theory]
    [InlineData("SELECT TOP 3 Phone FROM dbo.Cust GROUP BY Phone")]
    [InlineData("SELECT Phone FROM dbo.Cust GROUP BY Phone ORDER BY COUNT(*) OFFSET 1 ROWS")]
    [InlineData("SELECT Phone, ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) FROM dbo.Cust GROUP BY Phone")]
    [InlineData("SELECT n FROM (SELECT Phone, COUNT(*) n FROM dbo.Cust GROUP BY Phone) d")]
    [InlineData("WITH g AS (SELECT Phone, COUNT(*) n FROM dbo.Cust GROUP BY Phone) SELECT TOP 1 n FROM g")]
    [InlineData("SELECT Phone FROM dbo.Cust GROUP BY Phone UNION ALL SELECT Name FROM dbo.Cust")]
    [InlineData("SELECT Phone FROM dbo.Cust GROUP BY Phone ORDER BY COUNT(*)")]
    public void Grouping_on_a_masked_column_cannot_turn_hidden_order_into_a_value(string sql) =>
        Assert.False(Check(sql, Labels).Allowed, sql);

    [Theory]
    [InlineData("SELECT Phone, COUNT(*) FROM dbo.Cust GROUP BY Phone", "")]
    [InlineData("SELECT Phone, COUNT(*) FROM dbo.Cust GROUP BY Phone ORDER BY COUNT( * ) DESC", "1")]
    [InlineData("SELECT Phone, COUNT(*) AS n FROM dbo.Cust GROUP BY Phone ORDER BY n DESC", "1")]
    [InlineData("SELECT Grp, Phone, COUNT(*) FROM dbo.Cust GROUP BY Grp, Phone ORDER BY Grp, Id", "0")]
    public void The_server_is_told_how_to_order_grouped_rows(string sql, string keys)
    {
        var decision = Check(sql, Labels);
        Assert.True(decision.Allowed, decision.Reason);
        Assert.Equal(keys, string.Join(',', decision.SortTies!));
    }

    [Theory]
    [InlineData("SELECT TOP 1 Id, Phone FROM dbo.Cust UNION ALL SELECT 1, 'M' ORDER BY 1")]
    [InlineData("SELECT TOP 1 tag FROM (SELECT Id k, Phone v, 'real' tag FROM dbo.Cust UNION ALL SELECT 1, 'M', 'probe') d ORDER BY k")]
    [InlineData("SELECT STRING_AGG(tag, ',') FROM (SELECT Phone v, 'real' tag FROM dbo.Cust UNION ALL SELECT 'M', 'probe') d")]
    [InlineData("SELECT tag, ROW_NUMBER() OVER (ORDER BY k) FROM (SELECT Id k, Phone v, 'a' tag FROM dbo.Cust UNION ALL SELECT 1, 'M', 'b') d")]
    public void A_union_over_a_protected_column_cannot_turn_row_order_into_a_value(string sql) =>
        Assert.False(Check(sql).Allowed, sql);

    [Theory]
    [InlineData("SELECT Id, Phone FROM dbo.Cust UNION ALL SELECT Id, 'M' FROM dbo.Cust ORDER BY Id", "0")]
    [InlineData("SELECT d.v FROM (SELECT Phone v FROM dbo.Cust UNION ALL SELECT 'M') d", "")]
    public void Rows_of_such_a_union_are_reordered_by_the_server(string sql, string keys)
    {
        var decision = Check(sql);
        Assert.True(decision.Allowed, decision.Reason);
        Assert.Equal(keys, string.Join(',', decision.SortTies!));
    }

    [Theory]
    [InlineData("SELECT Phone, STRING_AGG(Name, ',') FROM dbo.Cust GROUP BY Phone")]
    [InlineData("SELECT Phone, STRING_AGG(Name, ',') WITHIN GROUP (ORDER BY Id) FROM dbo.Cust GROUP BY Phone")]
    public void Items_of_a_masked_group_cannot_be_joined_into_one_value(string sql) =>
        Assert.False(Check(sql, Rules with { AllowGroupByMasked = true }).Allowed, sql);

    [Fact]
    public void A_list_built_by_a_subquery_of_its_own_is_still_allowed_beside_a_masked_group()
    {
        var decision = Check("SELECT c.Phone, STUFF((SELECT ',' + x.Name FROM dbo.Cust x WHERE x.Id = c.Id "
            + "ORDER BY x.Id FOR XML PATH('')), 1, 1, '') FROM dbo.Cust c GROUP BY c.Id, c.Phone",
            Rules with { AllowGroupByMasked = true });
        Assert.True(decision.Allowed, decision.Reason);
    }

    [Fact]
    public void Ties_are_put_in_the_order_of_what_is_shown()
    {
        var result = new QueryResult(["p", "n"], [["c", 2], ["a", 2], ["d", 1], ["b", 1]], false, 1);

        Assert.Equal("a,c,b,d", string.Join(',', RowOrder.ByShownValue(result, [1]).Rows.Select(r => r[0])));
        Assert.Equal("a,b,c,d", string.Join(',', RowOrder.ByShownValue(result, []).Rows.Select(r => r[0])));
    }
}
