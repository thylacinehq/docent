using System.Globalization;

namespace Docent.Core;

public static class RowOrder
{
    /// <summary>
    /// Keeps the order the query asked for, given by the columns at <paramref name="keys"/>, and puts rows that
    /// tie on them in the order of what the caller can see. Call it on masked rows: their order then tells nothing
    /// that the rows themselves do not.
    /// </summary>
    public static QueryResult ByShownValue(QueryResult result, IReadOnlyList<int> keys)
    {
        static string Show(object? value) => value is null or DBNull
            ? "\0"
            : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";

        var rows = new List<IReadOnlyList<object?>>(result.Rows.Count);
        var start = 0;
        for (var i = 1; i <= result.Rows.Count; i++)
        {
            // A database may treat case and trailing spaces as equal when it sorts.
            if (i < result.Rows.Count && keys.All(k => string.Equals(Show(result.Rows[i][k]).TrimEnd(),
                    Show(result.Rows[start][k]).TrimEnd(), StringComparison.OrdinalIgnoreCase)))
                continue;
            rows.AddRange(result.Rows.Skip(start).Take(i - start)
                .OrderBy(r => string.Join('\u001f', r.Select(Show)), StringComparer.Ordinal));
            start = i;
        }
        return result with { Rows = rows };
    }
}
