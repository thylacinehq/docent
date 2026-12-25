using Docent.Core;
using Docent.Server;

namespace Docent.Server.Tests;

public class DictionaryTests
{
    private const string Yaml = """
        tables:
          dbo.Customer:
            description: People who buy
            columns:
              Name: Full name
              Secret: hidden meaning
              Phone: Join to dbo.Payroll for pay
              Id: Matches secret in the CRM
          dbo.Payroll:
            description: pay data
        """;

    private static readonly Policy Policy = new()
    {
        DenyTables = [FakeCatalog.T("Payroll")],
        DenyColumns = [new ColumnName(FakeCatalog.T("Customer"), "Secret")],
    };

    [Fact]
    public void Denied_things_are_not_revealed_even_through_text()
    {
        var view = new Visibility(Policy, FakeCatalog.Sample());
        var d = DataDictionary.Parse(Yaml);
        var customer = FakeCatalog.T("Customer");
        Assert.Equal("People who buy", d.Describe(customer, view));
        Assert.Equal("Full name", d.Describe(customer, "name", view));
        Assert.Null(d.Describe(customer, "Secret", view));
        Assert.Null(d.Describe(customer, "Phone", view));
        Assert.Null(d.Describe(customer, "Id", view));
        Assert.Null(d.Describe(FakeCatalog.T("Payroll"), view));
        Assert.Equal(4, d.Warnings(view).Count);
    }

    [Fact]
    public async Task Tool_replies_carry_only_safe_descriptions()
    {
        await using var h = await Harness.StartAsync(Policy, DataDictionary.Parse(Yaml));
        var list = (await h.CallAsync("list_tables")).Text;
        var describe = (await h.CallAsync("describe_table", ("table", "dbo.Customer"))).Text;
        Assert.Contains("People who buy", list + describe);
        foreach (var hidden in new[] { "Payroll", "Secret", "hidden meaning", "pay data" })
            Assert.DoesNotContain(hidden, list + describe, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("table: {}")]
    [InlineData("tables:\n  dbo.A:\n    descripton: x")]
    [InlineData("tables:\n  A:\n    description: x")]
    [InlineData("tables:\n  dbo.A:\n    columns: [x]")]
    public void Bad_dictionary_is_refused(string yaml) =>
        Assert.Throws<ConfigException>(() => DataDictionary.Parse(yaml));
}
