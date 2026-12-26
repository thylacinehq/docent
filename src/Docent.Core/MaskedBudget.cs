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

/// <summary>
/// What a result costs against <see cref="Policy.MaxChars"/>. Every column name and every value costs at least
/// <see cref="Least"/>, so empty and NULL ones cannot add up without limit.
/// </summary>
public static class ResultBudget
{
    public const int Least = 4;

    public static long Charge(long length) => Math.Max(length, Least);

    /// <summary>The characters left for values once the column names are paid for.</summary>
    public static long AfterColumns(Policy policy, IReadOnlyList<string> columns)
    {
        if (columns.Count > policy.MaxColumns)
            throw new QueryFailedException($"The query returns {columns.Count} columns; at most {policy.MaxColumns} are "
                + "allowed. Select fewer.");
        var left = policy.MaxChars - columns.Sum(c => Charge(c.Length));
        return left >= 0 ? left : throw new QueryFailedException(
            "The column names alone are longer than the result limit. Select fewer columns or use shorter aliases.");
    }
}
