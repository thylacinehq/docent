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
        Assert.DoesNotContain("DENY", script);
    }

    [Fact]
    public void Quotes_denied_names_and_denies_before_granting()
    {
        var script = LeastPrivilegeScript.For("db", "o'r]", ["dbo"],
            [new("dbo", "a]b'c")], [new(new("x y", "T"), "c'; DROP TABLE t;--")]);
        Assert.Contains("INSERT @wanted VALUES (N'[dbo].[a]]b''c]', NULL);", script);
        Assert.Contains("INSERT @wanted VALUES (N'[x y].[T]', N'c''; DROP TABLE t;--');", script);
        Assert.Contains("N' TO [o''r]]];'", script);
        Assert.Contains("IF SUSER_ID(N'o''r]') IS NULL", script);
        Assert.True(script.IndexOf("EXEC (@sql);", StringComparison.Ordinal)
                    < script.IndexOf("GRANT SELECT ON SCHEMA::", StringComparison.Ordinal));
    }
}
