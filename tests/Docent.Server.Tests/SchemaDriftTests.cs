namespace Docent.Server.Tests;

public sealed class SchemaDriftTests
{
    private static (string, object?) Sql => ("sql", "SELECT * FROM dbo.Customer");

    [Fact]
    public async Task A_changed_table_is_not_even_queried()
    {
        await using var h = await Harness.StartAsync();
        h.Catalog.Current = _ => false;

        var (text, error) = await h.CallAsync("run_readonly_query", Sql);

        Assert.True(error);
        Assert.Contains("has changed since Docent started", text);
        Assert.Equal(0, h.Runner.Calls);
        Assert.Contains("has changed", Assert.Single(h.Audit.Entries).Reason);
    }

    [Fact]
    public async Task A_change_while_the_query_runs_returns_no_rows()
    {
        await using var h = await Harness.StartAsync();
        h.Catalog.Current = _ => h.Runner.Calls == 0;

        var (text, error) = await h.CallAsync("run_readonly_query", Sql);

        Assert.True(error);
        Assert.Equal(1, h.Runner.Calls);
        Assert.DoesNotContain("Asha", text);
    }

    [Fact]
    public async Task A_check_that_cannot_be_made_returns_no_rows_and_no_server_text()
    {
        await using var h = await Harness.StartAsync();
        h.Catalog.Current = _ => throw new InvalidOperationException("server detail CANARY");

        var (text, error) = await h.CallAsync("run_readonly_query", Sql);

        Assert.True(error);
        Assert.Equal(0, h.Runner.Calls);
        Assert.DoesNotContain("CANARY", text + h.Log);
    }
}
