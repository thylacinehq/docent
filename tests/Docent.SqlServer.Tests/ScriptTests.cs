namespace Docent.SqlServer.Tests;

public sealed class ScriptTests
{
    [Fact]
    public void Quotes_names_and_grants_no_more_than_read()
    {
        var script = LeastPrivilegeScript.For("my]db", "reader", ["dbo", "sales"]);
        Assert.Contains("USE [my]]db];", script);
        Assert.Contains("GRANT SELECT ON SCHEMA::[sales] TO [reader];", script);
        Assert.Contains("WITH DEFAULT_SCHEMA = [dbo];", script);
        Assert.Contains("GRANT VIEW DEFINITION TO [reader];", script);
        Assert.DoesNotContain("ALTER ROLE", script);
        Assert.DoesNotContain("GRANT EXECUTE", script);
    }
}
