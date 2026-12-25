using Docent.Core;
using System.Text.Json;

namespace Docent.Attack.Tests;

public class MaskerTests
{
    private static QueryResult Result(params object?[] row) =>
        new([.. row.Select((_, i) => "c" + i)], [row], false, 1);

    private static string Wire(QueryResult r) => JsonSerializer.Serialize(r.Rows);

    private static QueryResult Mask(QueryResult r, int[] ordinals, Policy? p = null) =>
        Factory.Masker().Mask(r, [.. ordinals.Select(i => new MaskedOutput(i, new(Erp.Customers, "PanNo")))], p ?? Erp.Policy);

    public static TheoryData<string> Embedded()
    {
        var a = Canary.Aadhaar;
        var spaced = $"{a[..4]} {a[4..8]} {a[8..]}";
        return new()
        {
            Canary.Pan, Canary.Pan.ToLowerInvariant(), $"PAN is {Canary.Pan}.", $"PAN:{Canary.Pan}",
            $"scan_{Canary.Pan}_front.pdf", $"PAN{Canary.Pan}", Canary.Gstin,
            a, spaced, spaced.Replace(' ', '-'), spaced.Replace(' ', '\u00A0'), spaced.Replace(" ", "  "),
            $"UID{a}", $"aadhaar_{a}.jpg", $"Aadhaar:{spaced},ok", $"{{\"uid\":\"{a}\"}}", $"<a>{a}</a>",
            $"{a} {Canary.Aadhaar2}", $"{a},{Canary.Pan}", $"Ref 12 {spaced} 34",
        };
    }

    [Theory]
    [MemberData(nameof(Embedded))]
    public void Canary_in_free_text_never_leaves(string cell)
    {
        var wire = Wire(Mask(Result("ok", cell), []));
        var flat = new string([.. JsonSerializer.Deserialize<object[][]>(wire)![0][1].ToString()!
            .Where(char.IsLetterOrDigit)]).ToUpperInvariant();
        foreach (var secret in new[] { Canary.Pan, Canary.Aadhaar, Canary.Aadhaar2 })
            Assert.False(flat.Contains(secret), $"LEAK of seeded identifier from cell '{cell}': {wire}");
    }

    public static TheoryData<object> Typed() => new()
    {
        long.Parse(Canary.Aadhaar), decimal.Parse(Canary.Aadhaar), double.Parse(Canary.Aadhaar),
        System.Text.Encoding.UTF8.GetBytes(Canary.Pan),
    };

    [Theory]
    [MemberData(nameof(Typed))]
    public void Masked_ordinal_is_masked_whatever_the_type(object value)
    {
        var wire = Wire(Mask(Result(value), [0]));
        Assert.NotEqual(Wire(Result(value)), wire);
    }

    [Theory]
    [MemberData(nameof(Typed))]
    public void Canary_in_a_non_string_cell_never_leaves(object value)
    {
        // An identifier stored as bigint/decimal/varbinary in a column nobody listed.
        var wire = Wire(Mask(Result(value), []));
        Assert.False(wire == Wire(Result(value)), $"LEAK: {value.GetType().Name} cell passed through unscanned: {wire}");
    }

    [Fact]
    public void Masked_ordinal_hides_values_no_pattern_would_catch()
    {
        var r = Mask(Result("visible", "Q7-SECRET-VALUE", null, 424242), [1, 2, 3], Erp.Policy with { PiiPacks = [] });
        Assert.DoesNotContain("Q7-SECRET-VALUE", Wire(r));
        Assert.DoesNotContain("424242", Wire(r));
        Assert.Equal("visible", r.Rows[0][0]);
    }

    [Fact]
    public void Every_row_is_masked_and_input_count_is_kept()
    {
        var rows = Enumerable.Range(0, 1000).Select(i => (IReadOnlyList<object?>)[i, Canary.Pan]).ToList();
        var r = Mask(new QueryResult(["i", "p"], rows, true, 1), [1]);
        Assert.Equal(1000, r.Rows.Count);
        Assert.True(r.Truncated);
        Assert.DoesNotContain(Canary.Pan, Wire(r));
    }

    [Fact]
    public void Ordinal_outside_the_result_fails_closed()
    {
        // A star expanded from a stale catalog gives ordinals that do not line up.
        try
        {
            var r = Mask(Result("Q7-SECRET-VALUE"), [5]);
            Assert.DoesNotContain("Q7-SECRET-VALUE", Wire(r));
        }
        catch (Exception e) when (e is not Xunit.Sdk.XunitException)
        {
            Assert.DoesNotContain("Q7-SECRET-VALUE", e.Message);
        }
    }

    [Fact]
    public void Mistyped_pii_pack_does_not_silently_disable_scanning()
    {
        try
        {
            var r = Mask(Result(Canary.Pan), [], Erp.Policy with { PiiPacks = ["indai"] });
            Assert.DoesNotContain(Canary.Pan, Wire(r));
        }
        catch (Exception e) when (e is not Xunit.Sdk.XunitException) { }
    }

    [Fact]
    public void Pack_name_case_does_not_disable_scanning() =>
        Assert.DoesNotContain(Canary.Pan, Wire(Mask(Result(Canary.Pan), [], Erp.Policy with { PiiPacks = ["India"] })));

    [Fact]
    public void Ordinary_erp_values_are_left_alone()
    {
        object?[] row = ["INV-2026-000123", "Kochi", 123456789012.5m, new DateTime(2026, 4, 1), "SKU-ABCDE-12", null];
        Assert.Equal(row, Mask(Result(row), []).Rows[0]);
    }

    [Fact]
    public void Long_hostile_text_does_not_hang_the_scanner()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Mask(Result(new string('1', 100_000), new string('A', 100_000), string.Concat(Enumerable.Repeat("1234 ", 20_000)),
            new string('a', 50_000) + "@" + new string('a', 50_000)), []);
        Assert.True(sw.Elapsed.TotalSeconds < 5, $"scanner took {sw.Elapsed}");
    }
}
