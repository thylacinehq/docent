using Docent.Core;
using Docent.Server;

namespace Docent.Server.Tests;

public class EngineTests
{
    private static DocentConfig Parse(string yaml) => ConfigLoader.Parse(yaml, Path.GetTempPath(), ["india", "uae"]);

    [Theory]
    [InlineData("{}", Engine.SqlServer, 1000)]
    [InlineData("engine: sqlserver", Engine.SqlServer, 1000)]
    [InlineData("engine: postgres", Engine.Postgres, 1_000_000)]
    [InlineData("engine: mysql", Engine.MySql, 0)]
    public void The_engine_picks_the_cost_limit(string yaml, Engine engine, int limit)
    {
        var config = Parse(yaml);
        Assert.Equal((engine, limit), (config.Engine, config.Policy.QueryCostLimit));
    }

    [Theory]
    [InlineData("engine: oracle")]
    [InlineData("engine: Postgres")]
    [InlineData("engine: postgres\nallow_nolock: true")]
    [InlineData("engine: mysql\nquery_cost_limit: 1000")]
    public void A_setting_the_engine_does_not_have_is_refused(string yaml) =>
        Assert.Throws<ConfigException>(() => Parse(yaml));

    [Fact]
    public void MySql_is_wired_to_its_own_query_check() =>
        Assert.IsType<Docent.MySql.Gate.MySqlQueryGate>(Wiring.Create(Engine.MySql).Gate);

    [Fact]
    public void The_AI_is_told_what_the_MySql_check_refuses()
    {
        var policy = new Policy { MaskColumns = [new(new("erp", "customers"), "phone")] };
        var text = DocentTools.QueryDescription(policy, Engine.MySql);
        foreach (var rule in new[]
            { "database.table", "comments", "double quotes", "backslashes", "||", "WITH RECURSIVE", "USING", "UNION ALL", "IS NULL" })
            Assert.Contains(rule, text);
        Assert.Contains("MySQL", DocentTools.InstructionsFor(Engine.MySql));
        Assert.DoesNotContain("SQL Server", text);
    }

    [Fact]
    public void The_AI_is_told_which_database_it_is_writing_for()
    {
        var text = DocentTools.QueryDescription(new Policy(), Engine.Postgres);
        Assert.Contains("PostgreSQL", text);
        Assert.Contains("LIMIT", text);
        Assert.DoesNotContain("T-SQL", text);
        Assert.DoesNotContain("SQL Server", DocentTools.InstructionsFor(Engine.Postgres));
        Assert.Contains("SQL Server", DocentTools.InstructionsFor(Engine.SqlServer));
    }
}
