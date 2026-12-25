using Docent.Core;

namespace Docent.SqlServer.Tests;

[Collection("sql")]
public sealed class CatalogTests(ErpDatabase db)
{
    private Task<SqlServerCatalog> Load() => SqlServerCatalog.LoadAsync(db.ReaderConnection, default);

    private static TableName T(string name, string schema = "dbo") => new(schema, name);

    [LiveTheory]
    [InlineData("EMPMST01", ObjectKind.Table, "EMPMST01")]
    [InlineData("VW_EMP", ObjectKind.View, "EMPMST01")]
    [InlineData("VW_PAY", ObjectKind.View, "EMPMST01,SALHDR")]
    [InlineData("SYN_EMP", ObjectKind.Synonym, "EMPMST01")]
    [InlineData("SYN_PAY", ObjectKind.Synonym, "EMPMST01,SALHDR")]
    [InlineData("VW_VIASYN", ObjectKind.View, "EMPMST01")]
    [InlineData("VW_PUREFN", ObjectKind.View, "EMPMST01")]
    [InlineData("VW_STAR", ObjectKind.View, "SALHDR")]
    [InlineData("VW_XML", ObjectKind.View, "DOCS")]
    [InlineData("VW_JOINED", ObjectKind.View, "EMPMST01")]
    public async Task Expands_to_base_tables(string name, ObjectKind kind, string tables)
    {
        var catalog = await Load();
        var found = catalog.Find(T(name.ToLowerInvariant()));
        Assert.True(found is not null,
            catalog.Excluded.FirstOrDefault(e => e.Name.Equals(T(name)))?.Reason ?? "not listed at all");
        Assert.Equal(kind, found.Kind);
        Assert.Equal(tables.Split(','), found.BaseTables.Select(t => t.Name).Order(StringComparer.Ordinal));
    }

    [LiveFact]
    public async Task Lists_columns_in_order_and_follows_synonyms()
    {
        var catalog = await Load();
        Assert.Equal(["EMPNO", "EMPNM", "PANNO", "BASSAL"], catalog.Find(T("EMPMST01"))!.Columns);
        Assert.Equal(["EMPNM", "NETAMT"], catalog.Find(T("SYN_PAY"))!.Columns);
    }

    [LiveFact]
    public async Task Views_carry_their_definition_and_nothing_else_does()
    {
        var catalog = await Load();
        Assert.StartsWith("CREATE VIEW dbo.VW_EMP", catalog.Find(T("VW_EMP"))!.Definition!.TrimStart());
        Assert.Null(catalog.Find(T("EMPMST01"))!.Definition);
        Assert.Null(catalog.Find(T("SYN_PAY"))!.Definition);
    }

    [LiveFact]
    public async Task A_base_table_in_an_unreadable_schema_is_still_named()
    {
        var catalog = await Load();
        Assert.Null(catalog.Find(T("BANKDTL", "hidden")));
        Assert.Equal([T("BANKDTL", "hidden")], catalog.Find(T("VW_CHAIN"))!.BaseTables);
    }

    [LiveTheory]
    [InlineData("VW_FNREAD")]
    [InlineData("VW_TVF")]
    [InlineData("CALC")]
    [InlineData("VW_XDB")]
    [InlineData("SYN_XDB")]
    [InlineData("SYN_LINKED")]
    [InlineData("SYN_MISSING")]
    [InlineData("VW_OVERXDB")]
    [InlineData("VW_SECRET")]
    [InlineData("VW_REMOTEWORD")]
    [InlineData("VW_SYSONLY")]
    [InlineData("VW_SYS")]
    [InlineData("PRICE_HIST")]
    [InlineData("TF_PAN")]
    public async Task Leaves_out_what_it_cannot_fully_resolve(string name)
    {
        var catalog = await Load();
        Assert.Null(catalog.Find(T(name)));
    }

    [LiveTheory]
    [InlineData("dbo.GRW")]
    [InlineData("dbo.SYN_GRW")]
    public async Task A_stale_star_view_is_left_out_until_refreshed(string source)
    {
        await db.Sa("CREATE TABLE dbo.GRW (A int, B int)");
        await db.Sa("CREATE SYNONYM dbo.SYN_GRW FOR dbo.GRW");
        await db.Sa($"CREATE VIEW dbo.VW_GRW AS SELECT * FROM {source}");
        try
        {
            await Task.Delay(50);
            await db.Sa("ALTER TABLE dbo.GRW DROP COLUMN B; ALTER TABLE dbo.GRW ADD PAN varchar(10)");
            Assert.Null((await Load()).Find(T("VW_GRW")));

            await db.Sa("EXEC sp_refreshview 'dbo.VW_GRW'");
            Assert.Equal(["A", "PAN"], (await Load()).Find(T("VW_GRW"))!.Columns);
        }
        finally
        {
            await db.Sa("DROP VIEW dbo.VW_GRW");
            await db.Sa("DROP TABLE dbo.GRW");
            await db.Sa("DROP SYNONYM dbo.SYN_GRW");
        }
    }
}
