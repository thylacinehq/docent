using Docent.Core;
using Docent.Server;

namespace Docent.Server.Tests;

public class ConfigTests
{
    private static readonly string[] Packs = ["india", "uae"];
    private static readonly string Base = Path.GetTempPath();
    private static DocentConfig Parse(string yaml) => ConfigLoader.Parse(yaml, Base, Packs);

    [Fact]
    public void Empty_map_gives_defaults()
    {
        var c = Parse("{}");
        Assert.Equal("DOCENT_CONNECTION", c.ConnectionEnv);
        Assert.Equal(new Policy().MaxRows, c.Policy.MaxRows);
        Assert.False(c.Policy.AllowNoLock);
        Assert.False(c.Policy.AllowGroupByMasked);
        Assert.Equal(Path.GetFullPath("docent-audit.jsonl", Base), c.AuditFile);
        Assert.Null(c.DictionaryFile);
    }

    [Fact]
    public void Every_key_maps()
    {
        var c = Parse("""
            connection_env: MY_CONN
            audit_file: logs/a.jsonl
            dictionary: d.yaml
            deny_tables: [dbo.Payroll, "[sales].[Order.Details]"]
            deny_columns: [dbo.Users.Hash]
            mask_columns:
              - dbo.Customer.Phone
            allow_nolock: true
            allow_group_by_masked: true
            max_rows: 10
            max_chars: 2000
            timeout_ms: 500
            lock_timeout_ms: 0
            query_cost_limit: 0
            pii_packs: [india, UAE]
            """);
        var p = c.Policy;
        Assert.Equal([new("dbo", "Payroll"), new("sales", "Order.Details")], p.DenyTables);
        Assert.Equal("Hash", p.DenyColumns.Single().Column);
        Assert.Equal("Phone", p.MaskColumns.Single().Column);
        Assert.True(p.AllowNoLock && p.AllowGroupByMasked);
        Assert.Equal((10, 2000, 500, 0), (p.MaxRows, p.MaxChars, p.TimeoutMs, p.LockTimeoutMs));
        Assert.Equal(0, p.QueryCostLimit);
        Assert.Equal(["india", "uae"], p.PiiPacks);
        Assert.Equal(Path.GetFullPath("logs/a.jsonl", Base), c.AuditFile);
    }

    [Theory]
    [InlineData("")]
    [InlineData("deny_table: [dbo.X]")]
    [InlineData("Max_Rows: 5")]
    [InlineData("max_rows: 5\nmax_rows: 6")]
    [InlineData("max_rows: 0")]
    [InlineData("max_rows: -1")]
    [InlineData("max_rows: \"5\"")]
    [InlineData("max_rows: lots")]
    [InlineData("max_rows:")]
    [InlineData("allow_nolock: yes")]
    [InlineData("allow_nolock: \"true\"")]
    [InlineData("allow_group_by_masked: 1")]
    [InlineData("deny_tables: dbo.X")]
    [InlineData("deny_tables:")]
    [InlineData("deny_tables: [Payroll]")]
    [InlineData("deny_tables: [db.dbo.Payroll]")]
    [InlineData("deny_columns: [dbo.Users]")]
    [InlineData("pii_packs: [mars]")]
    [InlineData("- a list")]
    [InlineData("a: [")]
    [InlineData("{}\n---\n{}")]
    public void Bad_config_is_refused(string yaml) => Assert.Throws<ConfigException>(() => Parse(yaml));

    [Fact]
    public void A_pasted_connection_string_is_not_echoed()
    {
        var ex = Assert.Throws<ConfigException>(() => Parse("connection_env: \"Server=x;Password=hunter2\""));
        Assert.DoesNotContain("hunter2", ex.Message);
    }

    [Theory]
    [InlineData("dbo.Payrol", null)]
    [InlineData(null, "dbo.Customer.Phnoe")]
    [InlineData(null, "dbo.Custmer.Phone")]
    public void Misspelt_policy_names_are_refused(string? table, string? column)
    {
        var yaml = table is not null ? $"deny_tables: [{table}]" : $"mask_columns: [{column}]";
        Assert.Throws<ConfigException>(() => ConfigLoader.CheckAgainstCatalog(Parse(yaml).Policy, Loaded()));
    }

    [Fact]
    public void Matching_names_pass_in_any_case() => ConfigLoader.CheckAgainstCatalog(
        Parse("deny_tables: [DBO.payroll]\nmask_columns: [dbo.customer.PHONE]").Policy, Loaded());

    private static LoadedCatalog Loaded() => new(FakeCatalog.Sample(), [(new("dbo", "Hidden"), "no SELECT permission")]);

    [Fact]
    public void Names_the_catalog_left_out_are_not_typos() => ConfigLoader.CheckAgainstCatalog(
        Parse("deny_tables: [dbo.Hidden]\nmask_columns: [dbo.Hidden.Anything]").Policy, Loaded());
}
