using Docent.Core;

namespace Docent.MySql.Tests;

[Collection("mysql")]
public sealed class CatalogTests(ErpDatabase db)
{
    private Task<MySqlCatalog> Load() => MySqlCatalog.LoadAsync(db.ReaderConnection, default);

    [LiveFact]
    public async Task Denied_columns_are_listed_by_name_and_invisible_ones_are_not()
    {
        var table = (await Load()).Find(db.T("empmst01"))!;
        Assert.Equal(["EMPNO", "EMPNM", "PANNO", "BASSAL", "PAN_COPY", "PAN_UP", "NEXTNO"], table.Columns);
        var computed = table.Computed.ToDictionary(c => c.Name);
        Assert.True(computed["PAN_COPY"].PlainCopy);
        Assert.Equal(["PANNO"], computed["PAN_COPY"].Reads);
        Assert.False(computed["PAN_UP"].PlainCopy);
        Assert.False(computed["NEXTNO"].PlainCopy);
    }

    [LiveFact]
    public async Task The_policy_is_covered_over_generated_columns()
    {
        var covered = db.Policy.CoveringComputed(await Load());
        Assert.Contains(covered.DenyColumns, c => c.Column == "PAN_COPY");
        Assert.Contains(covered.DenyColumns, c => c.Column == "PAN_UP");
    }

    [LiveFact]
    public async Task Views_are_expanded_and_carry_their_full_definition()
    {
        var view = (await Load()).Find(db.T("VW_SAL2"))!;
        Assert.Equal(ObjectKind.View, view.Kind);
        Assert.Equal([db.T("SALHDR")], view.BaseTables);
        Assert.StartsWith("CREATE ", view.Definition);
        Assert.Contains($"`{db.Database}`.`VW_SAL`", view.Definition);
    }

    [LiveFact]
    public async Task A_table_reached_by_two_paths_is_not_a_circle() =>
        Assert.Equal([db.T("SALHDR")], (await Load()).Find(db.T("VW_DIAMOND"))!.BaseTables);

    [LiveFact]
    public async Task What_the_login_cannot_read_is_left_out_with_a_reason()
    {
        var catalog = await Load();
        var excluded = catalog.Excluded.Select(e => e.Name.Name).Order(StringComparer.OrdinalIgnoreCase).ToList();
        Assert.Equal(["BANKDTL", "VW_BANK", "VW_CTE", "VW_EMP", "VW_EMPNAMES", "VW_EXISTS", "VW_FN", "VW_INV_OVER_DEF",
            "VW_INV_PAN", "VW_OVER", "VW_SUB", "VW_SYS", "VW_UNION", "VW_XDB"],
            excluded);
        Assert.Equal(["EMPMST01", "SALHDR", "VW_DIAMOND", "VW_INV_NAMES", "VW_SAL", "VW_SAL2"],
            catalog.All.Select(o => o.Name.Name));
    }
}
