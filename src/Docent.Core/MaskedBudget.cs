namespace Docent.Core;

/// <summary>
/// How a runner counts masked columns. Each value costs a fixed amount of the character budget, so where the
/// result is cut does not tell how long hidden values are. What they may hold in memory is capped on its own.
/// </summary>
public sealed class MaskedBudget(Policy policy)
{
    public const int Cost = 32;
    private readonly HashSet<int> _columns = [.. policy.FixedCostColumns];

    public long RawLeft { get; set; } = Math.Max(10L * policy.MaxChars, 4_000_000);
    public bool Fixed(int ordinal) => _columns.Contains(ordinal);
}
