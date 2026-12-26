using Docent.Core;
using Docent.MySql;

namespace Docent.MySql.Gate.Tests;

public class LeakFixTests
{
    private static readonly FakeCatalog Typed = Build();

    private static FakeCatalog Build()
    {
        var c = new FakeCatalog();
        TableName cust = new("db", "cust"), ordered = new("db", "ordered"), view = new("db", "v_ordered");
        c.Add(new(cust, ObjectKind.Table, ["id", "name", "notes", "phone", "bin", "grp"], [cust])
        {
            Families = ["int", "text", "text", "text", "binary", "int"],
        });
        c.Add(new(ordered, ObjectKind.Table, ["id", "pan"], [ordered]) { IndexKeys = [new(ordered, "pan")] });
        c.Add(new(view, ObjectKind.View, ["id"], [ordered])
        {
            Definition = "select `db`.`ordered`.`id` AS `id` from `db`.`ordered`",
            IndexKeys = [new(ordered, "pan")],
        });
        // Views that put their rows in the order of what they do not show.
        c.View("db", "v_sorted", ["id"],
            "select `db`.`cust`.`id` AS `id` from `db`.`cust` order by `db`.`cust`.`phone`", cust);
        c.View("db", "v_grouped", ["n"],
            "select count(0) AS `n` from `db`.`cust` group by `db`.`cust`.`phone`", cust);
        return c;
    }

    private static ColumnName Cust(string column) => new(new("db", "cust"), column);

    private static readonly Policy Rules = new()
    {
        MaskColumns = [Cust("phone"), Cust("bin"), new(new("db", "ordered"), "pan")],
        TextColumns = [Cust("notes")],
    };

    private static GateDecision Check(string sql, Policy? policy = null) =>
        new MySqlQueryGate("db").Check(sql, policy ?? Rules, Typed);

    [Theory]
    [InlineData("SELECT notes FROM cust UNION ALL SELECT CAST(NULL AS SIGNED)")]
    [InlineData("SELECT notes FROM cust UNION ALL SELECT id FROM cust")]
    [InlineData("SELECT id FROM cust UNION ALL SELECT phone FROM cust")]
    [InlineData("SELECT phone FROM cust UNION ALL SELECT 1")]
    [InlineData("SELECT phone FROM cust UNION ALL SELECT NULL")]
    [InlineData("SELECT bin FROM cust UNION ALL SELECT name FROM cust")]
    [InlineData("SELECT bin FROM cust UNION ALL SELECT 'x'")]
    [InlineData("SELECT phone FROM cust UNION ALL SELECT x FROM (SELECT NULL AS x) d")]
    [InlineData("SELECT id FROM cust UNION ALL SELECT name FROM cust UNION ALL SELECT phone FROM cust")]
    [InlineData("SELECT p FROM (SELECT phone p FROM cust UNION ALL SELECT id FROM cust) d")]
    public void A_union_cannot_convert_a_protected_value(string sql) => Assert.False(Check(sql).Allowed, sql);

    [Theory]
    [InlineData("SELECT phone FROM cust UNION ALL SELECT name FROM cust")]
    [InlineData("SELECT notes FROM cust UNION ALL SELECT 'total'")]
    [InlineData("SELECT bin FROM cust UNION ALL SELECT bin FROM cust")]
    [InlineData("SELECT id, phone FROM cust UNION ALL SELECT 1, notes FROM cust")]
    public void A_union_of_one_type_is_allowed(string sql)
    {
        var decision = Check(sql);
        Assert.True(decision.Allowed, decision.Reason);
    }

    [Fact]
    public void Free_text_is_named_and_anything_but_text_in_it_is_redacted()
    {
        var decision = Check("SELECT name, notes FROM cust");
        Assert.Empty(decision.Masked);
        Assert.Equal(1, Assert.Single(decision.FreeText).Ordinal);
    }

    [Theory]
    [InlineData("SELECT id FROM ordered")]
    [InlineData("SELECT COUNT(*) FROM ordered")]
    [InlineData("SELECT id FROM v_ordered")]
    [InlineData("SELECT name FROM cust WHERE EXISTS (SELECT 1 FROM ordered)")]
    public void A_table_indexed_on_a_protected_column_is_refused_unless_the_operator_accepts_it(string sql)
    {
        Assert.Contains("index", Check(sql).Reason);
        var accepted = Check(sql, Rules with { AllowIndexOrderLeak = true });
        Assert.True(accepted.Allowed, accepted.Reason);
        Assert.True(Check(sql, new Policy()).Allowed);
    }

    private static readonly Policy Labels = Rules with { AllowGroupByMasked = true };

    [Theory]
    [InlineData("SELECT phone FROM cust GROUP BY phone LIMIT 3")]
    [InlineData("SELECT phone, ROW_NUMBER() OVER () FROM cust GROUP BY phone")]
    [InlineData("SELECT n FROM (SELECT phone, COUNT(*) n FROM cust GROUP BY phone) d")]
    [InlineData("WITH g AS (SELECT phone, COUNT(*) n FROM cust GROUP BY phone) SELECT n FROM g")]
    [InlineData("SELECT phone FROM cust GROUP BY phone UNION ALL SELECT name FROM cust")]
    [InlineData("SELECT phone FROM cust GROUP BY phone ORDER BY COUNT(*)")]
    [InlineData("SELECT phone, COUNT(*) FROM cust GROUP BY phone WITH ROLLUP")]
    [InlineData("SELECT phone, GROUP_CONCAT(name) FROM cust GROUP BY phone")]
    [InlineData("SELECT phone, (SELECT GROUP_CONCAT(c.name)) FROM cust c GROUP BY phone")]
    [InlineData("(SELECT phone FROM cust GROUP BY phone ORDER BY COUNT(*)) ORDER BY 1")]
    public void Grouping_on_a_masked_column_cannot_turn_hidden_order_into_a_value(string sql) =>
        Assert.False(Check(sql, Labels).Allowed, sql);

    [Theory]
    [InlineData("SELECT phone, COUNT(*) FROM cust GROUP BY phone", "")]
    [InlineData("SELECT phone, COUNT(*) FROM cust GROUP BY phone ORDER BY count(*) DESC", "1")]
    [InlineData("SELECT phone, COUNT(*) AS n FROM cust GROUP BY phone ORDER BY n DESC", "1")]
    [InlineData("SELECT grp, phone, COUNT(*) FROM cust GROUP BY grp, phone ORDER BY grp, id", "0")]
    public void The_server_is_told_how_to_order_grouped_rows(string sql, string keys)
    {
        var decision = Check(sql, Labels);
        Assert.True(decision.Allowed, decision.Reason);
        Assert.Equal(keys, string.Join(',', decision.SortTies!));
    }

    [Theory]
    [InlineData("SELECT id, phone FROM cust UNION ALL SELECT 1, 'M' ORDER BY 1 LIMIT 1")]
    [InlineData("SELECT GROUP_CONCAT(tag) FROM (SELECT phone v, 'real' tag FROM cust UNION ALL SELECT 'M', 'probe') d")]
    [InlineData("SELECT tag, ROW_NUMBER() OVER (ORDER BY k) FROM (SELECT id k, phone v, 'a' tag FROM cust UNION ALL SELECT 1, 'M', 'b') d")]
    public void A_union_over_a_protected_column_cannot_turn_row_order_into_a_value(string sql) =>
        Assert.False(Check(sql).Allowed, sql);

    [Theory]
    [InlineData("SELECT id, phone FROM cust UNION ALL SELECT id, 'M' FROM cust ORDER BY id", "0")]
    [InlineData("SELECT d.v FROM (SELECT phone v FROM cust UNION ALL SELECT 'M') d", "")]
    [InlineData("SELECT id FROM v_sorted", "")]
    [InlineData("SELECT n FROM v_grouped", "")]
    public void Rows_that_could_follow_hidden_values_are_reordered_by_the_server(string sql, string keys)
    {
        var decision = Check(sql);
        Assert.True(decision.Allowed, decision.Reason);
        Assert.Equal(keys, string.Join(',', decision.SortTies!));
    }

    [Fact]
    public void Ties_are_judged_as_loosely_as_a_MySQL_collation_sorts()
    {
        var result = new QueryResult(["k", "v"], [["é", "b"], ["E", "a"], ["f", "c"]], false, 1);

        Assert.Equal("a,b,c", string.Join(',', RowOrder.ByShownValue(result, [0]).Rows.Select(r => r[1])));
    }

    // How MySQL stores SUM(total) AS total: the output often has the name of the column it is computed from.
    [Fact]
    public void A_view_whose_output_is_named_like_the_column_behind_it_can_be_read()
    {
        var c = new FakeCatalog();
        c.View("erp", "v_sum", ["customer_id", "total"],
            "select `erp`.`orders`.`customer_id` AS `customer_id`,sum(`erp`.`orders`.`total`) AS `total` "
            + "from `erp`.`orders` group by `erp`.`orders`.`customer_id`", new TableName("erp", "orders"));
        var decision = new MySqlQueryGate("erp").Check("SELECT total FROM v_sum", new Policy(), c);
        Assert.True(decision.Allowed, decision.Reason);

        // And a hidden value still cannot come out under such a name.
        c.View("erp", "v_sum", ["total"],
            "select concat(`erp`.`customers`.`pan`) AS `total` from `erp`.`customers`", new TableName("erp", "customers"));
        Assert.False(new MySqlQueryGate("erp").Check("SELECT total FROM v_sum", Erp.Policy, c).Allowed);
    }

    // The lexer reads text the way this mode does.
    [Theory]
    [InlineData("ANSI")]
    [InlineData("ANSI_QUOTES")]
    [InlineData("PIPES_AS_CONCAT")]
    [InlineData("NO_BACKSLASH_ESCAPES")]
    [InlineData("IGNORE_SPACE")]
    [InlineData("HIGH_NOT_PRECEDENCE")]
    [InlineData("REAL_AS_FLOAT")]
    [InlineData("ORACLE")]
    [InlineData("MSSQL")]
    public void The_runner_does_not_set_a_mode_that_changes_how_text_is_read(string mode) =>
        Assert.DoesNotContain(mode, MySqlQueryRunner.SqlMode.Split(','));

    [Fact]
    public void The_runner_keeps_the_server_from_picking_arbitrary_values_in_a_group() =>
        Assert.Contains("ONLY_FULL_GROUP_BY", MySqlQueryRunner.SqlMode.Split(','));
}
