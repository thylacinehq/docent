using Docent.Core;

namespace Docent.Postgres.Tests;

[Collection("pg")]
public sealed class CatalogTests(Server db)
{
    private static TableName T(string name, string schema = "public") => new(schema, name);

    [LiveFact]
    public async Task Tables_views_and_what_they_read()
    {
        var catalog = await PostgresCatalog.LoadAsync(db.Reader, default);

        var table = catalog.Find(T("EMPMST01"))!;
        Assert.Equal(ObjectKind.Table, table.Kind);
        Assert.Equal(["empno", "empnm", "panno", "bassal"], table.Columns);
        Assert.Equal([T("empmst01")], table.BaseTables);

        var view = catalog.Find(T("vw_pay"))!;
        Assert.Equal(ObjectKind.View, view.Kind);
        Assert.Equal(["empmst01", "salhdr"], view.BaseTables.Select(t => t.Name).Order());
        Assert.StartsWith("CREATE VIEW \"public\".\"vw_pay\" AS", view.Definition);
        Assert.Contains("public.vw_emp", view.Definition);

        Assert.Equal([T("salhdr")], catalog.Find(T("mv_pay"))!.BaseTables);
        Assert.Equal(["plain_part", "plain_part_1"], catalog.Find(T("plain_part"))!.BaseTables.Select(t => t.Name).Order());
    }

    [LiveFact]
    public async Task Generated_columns_report_what_they_read()
    {
        var catalog = await PostgresCatalog.LoadAsync(db.Reader, default);
        var computed = catalog.Find(T("calc"))!.Computed.ToDictionary(c => c.Name);
        Assert.Equal(["a"], computed["copy"].Reads);
        Assert.True(computed["copy"].PlainCopy);
        Assert.Equal(["a", "b"], computed["total"].Reads);
        Assert.False(computed["total"].PlainCopy);

        var policy = new Policy { MaskColumns = [new(T("calc"), "a")] }.CoveringComputed(catalog);
        Assert.Contains(policy.MaskColumns, c => c.Column == "copy");
        Assert.Contains(policy.DenyColumns, c => c.Column == "total");
    }

    [LiveTheory]
    [InlineData("vw_userfn", "public", "user function")]
    [InlineData("vw_xml", "public", "query_to_xml")]
    [InlineData("vw_sys", "public", "system catalogs")]
    [InlineData("vw_sysonly", "public", "system catalogs")]
    [InlineData("vw_nobase", "public", "no base table")]
    [InlineData("pg_user", "public", "same name")]
    [InlineData("mixed", "public", "differs from it only by case")]
    [InlineData("twocols", "public", "columns differ only by case")]
    [InlineData("plain_part_1", "public", "query its parent")]
    [InlineData("vw_child", "public", "child table directly")]
    [InlineData("unreadable", "other", "no SELECT permission")]
    public async Task What_cannot_be_checked_is_left_out(string name, string schema, string reason)
    {
        var catalog = await PostgresCatalog.LoadAsync(db.Reader, default);
        Assert.Null(catalog.Find(T(name, schema)));
        Assert.Contains(catalog.Excluded, e => e.Name.Equals(T(name, schema)) && e.Reason.Contains(reason));
    }

    // Its owner can read other.unreadable, so it works on the server; the gate still has to see the name.
    [LiveFact]
    public async Task A_view_over_a_table_the_login_cannot_read_still_names_it()
    {
        var catalog = await PostgresCatalog.LoadAsync(db.Reader, default);
        Assert.Equal([T("unreadable", "other")], catalog.Find(T("vw_overunreadable"))!.BaseTables);
    }
}
