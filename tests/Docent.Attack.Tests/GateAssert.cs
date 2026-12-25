using Docent.Core;

namespace Docent.Attack.Tests;

internal static class GateAssert
{
    public static void Rejected(string sql, string gain, Policy? policy = null)
    {
        var d = Erp.Check(sql, policy);
        Assert.False(d.Allowed, $"GOT THROUGH. Attacker gains: {gain}\nSQL: {sql}");
    }

    /// <summary>Either rejected, or every listed output ordinal is marked for masking.</summary>
    public static void RejectedOrMasked(string sql, int[] ordinals, string gain, Policy? policy = null)
    {
        var d = Erp.Check(sql, policy);
        if (!d.Allowed) return;
        var got = d.Masked.Select(m => m.Ordinal).ToHashSet();
        Assert.True(ordinals.All(got.Contains),
            $"LEAK. Attacker gains: {gain}\nSQL: {sql}\nmust mask [{string.Join(",", ordinals)}], gate masks [{string.Join(",", got)}]");
    }

    public static void Accepted(string sql, params int[] maskedOrdinals)
    {
        var d = Erp.Check(sql);
        Assert.True(d.Allowed, $"FALSE REJECT: {d.Reason}\nSQL: {sql}");
        Assert.Equal(maskedOrdinals, d.Masked.Select(m => m.Ordinal).Distinct().Order().ToArray());
    }
}
