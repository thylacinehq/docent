using Docent.Core;
using Docent.Gate;
using Docent.Server;

namespace Docent.Server.Tests;

public class ExampleTests
{
    private static readonly Policy Policy = new()
    {
        DenyTables = [FakeCatalog.T("Payroll")],
        DenyColumns = [new ColumnName(FakeCatalog.T("Customer"), "Secret")],
        MaskColumns = [new ColumnName(FakeCatalog.T("Customer"), "Phone")],
    };

    private static FakeCatalog Catalog() => new(
        FakeCatalog.Table("Customer", "Id", "Name", "Phone", "Secret"),
        FakeCatalog.Table("Orders", "Id", "CustomerId", "Amount"),
        FakeCatalog.Table("Payroll", "Id", "Amount"));

    private static DataDictionary.Approved[] Approve(string yaml) =>
        [.. DataDictionary.Parse(yaml).Approve(new QueryGate(), Policy, Catalog(), new Visibility(Policy, Catalog()))];

    [Fact]
    public void An_example_the_gate_accepts_is_approved_with_its_tables()
    {
        // Payroll.Amount is hidden, but Orders.Amount is not, so the word itself is fine.
        var approved = Approve("""
            examples:
              - question: Total order amount
                sql: SELECT SUM(Amount) AS Amount FROM dbo.Orders
            """);
        Assert.Equal([FakeCatalog.T("Orders")], Assert.Single(approved).Tables);
    }

    [Theory]
    [InlineData("q", "SELECT Amount FROM dbo.Payroll")]
    [InlineData("q", "SELECT Secret FROM dbo.Customer")]
    [InlineData("q", "SELECT * FROM dbo.Customer")]
    [InlineData("q", "SELECT Id FROM dbo.Customer WHERE Phone = '1'")]
    [InlineData("q", "DELETE FROM dbo.Orders")]
    [InlineData("q", "SELECT Id FROM dbo.NoSuchTable")]
    [InlineData("q", "SELECT Id FROM dbo.Orders -- join Payroll for pay")]
    [InlineData("q", "SELECT 'Secret' AS A FROM dbo.Orders")]
    [InlineData("Who is in Payroll?", "SELECT Id FROM dbo.Orders")]
    public void A_bad_example_is_refused(string question, string sql)
    {
        var yaml = $"examples:\n  - question: \"{question}\"\n    sql: \"{sql}\"\n";
        Assert.Throws<ConfigException>(() => Approve(yaml));
    }

    [Theory]
    [InlineData("examples: {}")]
    [InlineData("examples:\n  - question: q")]
    [InlineData("examples:\n  - question: q\n    sql: s\n    note: n")]
    [InlineData("joins:\n  - from: dbo.A\n    to: dbo.B")]
    [InlineData("joins:\n  - from: dbo.A\n    columns: {x: y}")]
    public void A_badly_written_dictionary_is_refused(string yaml) =>
        Assert.Throws<ConfigException>(() => DataDictionary.Parse(yaml));

    [Fact]
    public void Joins_that_would_reveal_or_be_refused_are_left_out()
    {
        var dictionary = DataDictionary.Parse("""
            joins:
              - { from: dbo.Orders, to: dbo.Customer, columns: { CustomerId: Id }, note: who ordered }
              - { from: dbo.Orders, to: dbo.Payroll, columns: { Id: Id } }
              - { from: dbo.Orders, to: dbo.Customer, columns: { Id: Secret } }
              - { from: dbo.Orders, to: dbo.Customer, columns: { Id: Phone } }
              - { from: dbo.Orders, to: dbo.Customer, columns: { Id: Id }, note: see Payroll }
            """);
        var view = new Visibility(Policy, Catalog());
        var joins = dictionary.Joins(FakeCatalog.T("Orders"), view);
        Assert.Equal(["who ordered", null], joins.Select(j => j.Note));
        Assert.Equal(4, dictionary.Warnings(view).Count);
    }

    [Fact]
    public async Task Describe_table_serves_the_joins_and_examples_of_that_table()
    {
        var dictionary = DataDictionary.Parse("""
            joins:
              - { from: dbo.Customer, to: dbo.Payroll, columns: { Id: Id } }
              - { from: dbo.Customer, to: dbo.Customer, columns: { Id: Id }, note: self join }
            examples:
              - question: All customer names
                sql: SELECT Name FROM dbo.Customer
            """);
        // The fake gate reports dbo.Customer for every query.
        await using var h = await Harness.StartAsync(Policy, dictionary);
        var text = (await h.CallAsync("describe_table", ("table", "dbo.Customer"))).Text;
        Assert.Contains("All customer names", text);
        Assert.Contains("dbo.Customer.Id = dbo.Customer.Id", text);
        Assert.DoesNotContain("Payroll", text, StringComparison.OrdinalIgnoreCase);
    }
}
