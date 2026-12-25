using Docent.Core;

namespace Docent.Gate.Tests;

public class UaeMobileTests
{
    private static string Scan(string text)
    {
        var result = new QueryResult(["Notes"], [[text]], false, 0);
        var policy = new Policy { PiiPacks = ["uae"] };
        return (string)new ResultMasker().Mask(result, [], policy).Rows[0][0]!;
    }

    [Theory]
    [InlineData("+971501234567")]
    [InlineData("+971 50 123 4567")]
    [InlineData("00971-55-123-4567")]
    [InlineData("call 0501234567 today")]
    public void Uae_mobile_is_masked(string text) => Assert.DoesNotContain("123", Scan(text));

    [Theory]
    [InlineData("INV-20261234")]
    [InlineData("total 1501234567.00")]
    public void Other_numbers_are_left_alone(string text) => Assert.Equal(text, Scan(text));
}
