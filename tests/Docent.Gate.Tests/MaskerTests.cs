using Docent.Core;

namespace Docent.Gate.Tests;

/// <summary>All identifiers here are made up. 2341 2341 2346 is a checksum-valid dummy number.</summary>
public class MaskerTests
{
    private static readonly Policy India = new() { PiiPacks = ["india"] };
    private static readonly Policy Both = new() { PiiPacks = ["india", "uae"] };

    private static object? One(object? value, Policy? policy = null, bool masked = false)
    {
        var result = new QueryResult(["c"], [[value]], false, 1);
        IReadOnlyList<MaskedOutput> plan = masked ? [new(0, new(new("dbo", "T"), "c"))] : [];
        return new ResultMasker().Mask(result, plan, policy ?? India).Rows[0][0];
    }

    [Theory]
    [InlineData("id 2341 2341 2346 ok", "id [AADHAAR REDACTED] ok")]
    [InlineData("234123412346", "[AADHAAR REDACTED]")]
    [InlineData("2341-2341-2346", "[AADHAAR REDACTED]")]
    [InlineData("234123412345", "234123412345")]
    [InlineData("PAN ABCPE1234F.", "PAN ******234F.")]
    [InlineData("29ABCPE1234F1Z5", "***********F1Z5")]
    public void Scans_india(string input, string expected) => Assert.Equal(expected, One(input));

    [Theory]
    [InlineData("9876543210")]
    [InlineData("09876543210")]
    [InlineData("+919876543210")]
    [InlineData("call +91 98765 43210")]
    [InlineData("98765-43210")]
    public void Masks_mobiles(string input)
    {
        var output = (string)One(input)!;
        Assert.EndsWith("3210", output);
        Assert.DoesNotContain("98765", output);
    }

    [Theory]
    [InlineData("INV-2026-000123")]
    [InlineData("SI/26-27/004512")]
    [InlineData("12345.50")]
    [InlineData("2026-12-25")]
    [InlineData("ITEM9876543210")]
    public void Leaves_ordinary_text(string input) => Assert.Equal(input, One(input));

    [Fact]
    public void Email_is_masked_with_any_pack() =>
        Assert.Equal("mail t***@example.com", One("mail test.user@example.com"));

    [Fact]
    public void Emirates_id_needs_the_uae_pack()
    {
        Assert.Equal("[EMIRATES ID REDACTED]", One("784-1990-1234567-1", Both));
        Assert.Equal("[EMIRATES ID REDACTED]", One(784199012345671L, Both));
    }

    [Fact]
    public void Numbers()
    {
        Assert.Equal("[AADHAAR REDACTED]", One(234123412346L));
        Assert.Equal("[AADHAAR REDACTED]", One(234123412346m));
        Assert.Equal(125000.50m, One(125000.50m));
        Assert.Equal(42, One(42));
        Assert.Null(One(null));
        Assert.Equal("[binary]", One(new byte[] { 1, 2 }));
    }

    [Theory]
    [InlineData("9876543210", "******3210")]
    [InlineData("ABCPE1234F", "******234F")]
    [InlineData("secret", "****et")]
    [InlineData("abc", "****")]
    [InlineData("", "****")]
    [InlineData("test.user@example.com", "t***@example.com")]
    [InlineData("2341 2341 2346", "[REDACTED]")]
    public void Partially_masks_listed_columns(string input, string expected) =>
        Assert.Equal(expected, One(input, masked: true));

    [Fact]
    public void Masked_non_text_is_hidden_whole()
    {
        Assert.Equal("****", One(9876543210L, masked: true));
        Assert.Equal("****", One(new DateTime(2000, 1, 1), masked: true));
        Assert.Null(One(null, masked: true));
    }

    [Fact]
    public void Fails_closed_on_bad_plan_or_pack()
    {
        var result = new QueryResult(["c"], [["x"]], false, 1);
        var masker = new ResultMasker();
        Assert.Throws<QueryFailedException>(() => masker.Mask(result, [new(1, new(new("dbo", "T"), "c"))], India));
        Assert.Throws<QueryFailedException>(() => masker.Mask(result, [], new Policy { PiiPacks = ["mars"] }));
    }

    // The types MySQL's driver gives for TINYINT, unsigned integers and BIT.
    [Fact]
    public void Unsigned_and_small_integers_are_treated_like_the_signed_ones()
    {
        foreach (var value in new object[] { (sbyte)-5, (ushort)9, 4000000000u, 12500000000UL })
            Assert.Equal(value, One(value));
        Assert.Equal("[AADHAAR REDACTED]", One(234123412346UL));
        Assert.Equal("****", One(234123412346UL, masked: true));
    }

    [Fact]
    public void A_masked_value_that_is_not_text_shows_none_of_itself() =>
        Assert.Equal("****", One(new Version(1234, 5678), masked: true));

    [Fact]
    public void Masks_only_listed_ordinal_and_keeps_shape()
    {
        var result = new QueryResult(["a", "b"], [["hello", "worldwide"]], true, 7);
        var masked = new ResultMasker().Mask(result, [new(1, new(new("dbo", "T"), "b"))], India);
        Assert.Equal("hello", masked.Rows[0][0]);
        Assert.Equal("*****wide", masked.Rows[0][1]);
        Assert.True(masked.Truncated);
        Assert.Equal(["a", "b"], masked.Columns);
    }
}
