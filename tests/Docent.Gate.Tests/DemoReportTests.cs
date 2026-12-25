using Docent.Core;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace Docent.Gate.Tests;

/// <summary>The sample ERP reports, checked against a catalog built from the sample's own SQL.</summary>
public class DemoReportTests
{
    private static string Root()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (Directory.Exists(Path.Combine(d.FullName, "samples", "erp-demo")))
                return Path.Combine(d.FullName, "samples", "erp-demo");
        throw new InvalidOperationException("samples/erp-demo not found");
    }

    private sealed class Names : TSqlFragmentVisitor
    {
        public List<TableName> Tables { get; } = [];
        public override void Visit(NamedTableReference node) => Tables.Add(Name(node.SchemaObject));
    }

    private static TableName Name(SchemaObjectName n) => new(n.SchemaIdentifier?.Value ?? "dbo", n.BaseIdentifier.Value);

    private static FakeCatalog Catalog()
    {
        var catalog = new FakeCatalog();
        foreach (var file in new[] { "02_schema.sql", "04_views.sql" })
        {
            var text = File.ReadAllText(Path.Combine(Root(), "sql", file));
            var script = (TSqlScript)new TSql160Parser(true).Parse(new StringReader(text), out var errors);
            Assert.Empty(errors);
            foreach (var statement in script.Batches.SelectMany(b => b.Statements))
            {
                switch (statement)
                {
                    case CreateTableStatement t:
                        var table = Name(t.SchemaObjectName);
                        catalog.Table(table.ToString(), string.Join(',', t.Definition.ColumnDefinitions.Select(c => c.ColumnIdentifier.Value)));
                        break;
                    case CreateViewStatement v:
                        var names = new Names();
                        v.SelectStatement.Accept(names);
                        var columns = ((QuerySpecification)v.SelectStatement.QueryExpression).SelectElements
                            .Cast<SelectScalarExpression>()
                            .Select(e => e.ColumnName?.Value ?? ((ColumnReferenceExpression)e.Expression).MultiPartIdentifier.Identifiers[^1].Value);
                        catalog.View(Name(v.SchemaObjectName).ToString(), string.Join(',', columns),
                            text.Substring(v.StartOffset, v.FragmentLength),
                            names.Tables.Distinct().Select(n => n.ToString()).ToArray());
                        break;
                    case CreateSynonymStatement s:
                        var target = catalog.Find(Name(s.ForName))!;
                        catalog.Add(Name(s.Name).ToString(), ObjectKind.Synonym, string.Join(',', target.Columns), target.Name.ToString());
                        break;
                }
            }
        }
        return catalog;
    }

    /// <summary>Reads the three lists and two switches the gate needs from docent.yaml.</summary>
    private static Policy Policy()
    {
        var lists = new Dictionary<string, List<string>>();
        var flags = new HashSet<string>();
        var key = "";
        foreach (var raw in File.ReadAllLines(Path.Combine(Root(), "docent.yaml")))
        {
            var line = raw.Split('#')[0].TrimEnd();
            if (line.StartsWith("  - ")) lists[key].Add(line[4..].Trim());
            else if (line.Split(':', 2) is [var name, var value])
            {
                key = name;
                lists[key] = [];
                if (value.Trim() == "true") flags.Add(name);
            }
        }

        ColumnName Column(string s)
        {
            var parts = s.Split('.');
            return new(new(parts[0], parts[1]), parts[2]);
        }

        return new Policy
        {
            DenyTables = lists["deny_tables"].Select(FakeCatalog.Parse).ToList(),
            DenyColumns = lists["deny_columns"].Select(Column).ToList(),
            MaskColumns = lists["mask_columns"].Select(Column).ToList(),
            AllowNoLock = flags.Contains("allow_nolock"),
            AllowGroupByMasked = flags.Contains("allow_group_by_masked"),
        };
    }

    private static Dictionary<string, GateDecision> Run()
    {
        var catalog = Catalog();
        var policy = Policy();
        return Directory.GetFiles(Path.Combine(Root(), "queries"), "*.sql").Order()
            .ToDictionary(f => Path.GetFileNameWithoutExtension(f),
                f => new QueryGate().Check(File.ReadAllText(f), policy, catalog));
    }

    [Fact]
    public void Only_the_expected_reports_are_refused()
    {
        var results = Run();
        Assert.Equal(35, results.Count);
        var refused = results.Where(r => !r.Value.Allowed).Select(r => r.Key).ToList();

        // r10 and r13 declare variables, r35 builds a temp table.
        Assert.Equal(
            ["r10_ageing_as_on", "r13_customer_ledger", "r35_inactive_customers"],
            refused);
    }
}
