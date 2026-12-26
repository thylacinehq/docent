using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Docent.Core;

namespace Docent.Gate;

/// <summary>A value pattern the result scan replaces.</summary>
public sealed record Recognizer(
    string Name,
    Regex Pattern,
    Func<string, string> Replace,
    bool Numeric = false)
{
    /// <summary>Shortest text the pattern can match. Shorter text is not scanned.</summary>
    public int MinLength { get; init; }

    /// <summary>A character every match contains. Text without it is not scanned.</summary>
    public char? Needs { get; init; }

    /// <summary>Every match contains a digit, as \d defines one.</summary>
    public bool NeedsDigit { get; init; }

    internal bool CouldMatch(string text)
    {
        if (text.Length < MinLength || (Needs is { } needed && !text.Contains(needed))) return false;
        if (!NeedsDigit) return true;
        foreach (var c in text)
            if (char.IsDigit(c)) return true;
        return false;
    }
}

/// <summary>
/// Masks the columns the gate listed, then scans every value for known identifier patterns.
/// Pattern matching misses values that are split, encoded or written in an unlisted format.
/// </summary>
public sealed class ResultMasker : IResultMasker
{
    private const string Redacted = "[REDACTED]";

    /// <summary>New on every start, so labels cannot be matched against guesses made elsewhere.</summary>
    private static readonly byte[] LabelKey = RandomNumberGenerator.GetBytes(32);

    private readonly IReadOnlyDictionary<string, IReadOnlyList<Recognizer>> _packs;

    public ResultMasker(IReadOnlyDictionary<string, IReadOnlyList<Recognizer>>? packs = null) =>
        _packs = packs ?? DefaultPacks;

    /// <summary>What people put between the groups of an identifier.</summary>
    private const string Gap = @"[\s.\p{Pd}\u200b-\u200d\ufeff]{0,3}";

    private static Regex Pattern(string pattern) =>
        new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static readonly Recognizer Email = new("email",
        Pattern(@"(?<![\p{L}\p{N}._%+\-])[\p{L}\p{N}._%+\-]+@[\p{L}\p{N}\-]+(?:\.[\p{L}\p{N}\-]+)+"),
        value => value[0] + "***" + value[value.IndexOf('@')..]) { Needs = '@', MinLength = 5 };

    public static readonly IReadOnlyDictionary<string, IReadOnlyList<Recognizer>> DefaultPacks =
        new Dictionary<string, IReadOnlyList<Recognizer>>(StringComparer.OrdinalIgnoreCase)
        {
            ["india"] =
            [
                new("gstin", Pattern(@"(?<!\d)\d{2}[A-Z]{5}\d{4}[A-Z][A-Z0-9]Z[A-Z0-9](?!\d)"), KeepLast4) { NeedsDigit = true, MinLength = 15 },
                new("pan", Pattern(@"[A-Z]{3}[ABCFGHJLPT][A-Z]" + Gap + @"\d{4}" + Gap + @"[A-Z](?![A-Z0-9])"), KeepLast4) { NeedsDigit = true, MinLength = 10 },
                new("aadhaar", Pattern(@"(?<!\d)[2-9]\d{3}(?:" + Gap + @"\d{4}){2}(?!\d)"),
                    value => Verhoeff(value) ? "[AADHAAR REDACTED]" : value, Numeric: true) { NeedsDigit = true, MinLength = 12 },
                new("mobile", Pattern(@"(?<![A-Z0-9])(?:(?:\+|00)?91[ \-]?|0)?[6-9]\d{4}[ \-]?\d{5}(?!\d)"), KeepLast4) { NeedsDigit = true, MinLength = 10 },
            ],
            ["uae"] =
            [
                new("uae-mobile", Pattern(@"(?<![A-Z0-9])(?:(?:\+|00)?971[ \-]?|0)5\d[ \-]?\d{3}[ \-]?\d{4}(?!\d)"), KeepLast4) { NeedsDigit = true, MinLength = 10 },
                new("emirates-id", Pattern(@"(?<!\d)784[ \-]?\d{4}[ \-]?\d{7}[ \-]?\d(?!\d)"),
                    _ => "[EMIRATES ID REDACTED]", Numeric: true) { NeedsDigit = true, MinLength = 15 },
            ],
        };

    public QueryResult Mask(QueryResult result, IReadOnlyList<MaskedOutput> masked, Policy policy)
    {
        var recognizers = new List<Recognizer>();
        foreach (var pack in policy.PiiPacks)
        {
            if (!_packs.TryGetValue(pack, out var found))
                throw new QueryFailedException("The policy names an unknown PII pack. No data was returned.");
            recognizers.AddRange(found);
        }
        recognizers.Add(Email);

        var sources = new Dictionary<int, ColumnName>();
        foreach (var output in masked.Where(m => !m.FreeText)) sources[output.Ordinal] = output.Source;
        var freeText = masked.Where(m => m.FreeText).Select(m => m.Ordinal).ToHashSet();
        if (masked.Any(m => m.Ordinal < 0 || m.Ordinal >= result.Columns.Count)
            || result.Rows.Any(r => r.Count != result.Columns.Count))
            throw new QueryFailedException("The result did not match the masking plan. No data was returned.");

        var rows = result.Rows
            .Select(row => (IReadOnlyList<object?>)row
                .Select((value, i) => !sources.TryGetValue(i, out var source)
                    // Free text that arrives as anything else was converted, past what the patterns can read.
                    ? freeText.Contains(i) && value is not (null or DBNull or string) ? Redacted : Scan(value, recognizers)
                    : policy.AllowGroupByMasked ? Label(value, source)
                    : Partial(value, recognizers))
                .ToList())
            .ToList();
        var columns = result.Columns.Select(c => ScanText(c, recognizers)).ToList();
        return result with { Columns = columns, Rows = rows };
    }

    /// <summary>Equal values of one column get equal labels. Letters only, so no digits can show.</summary>
    private static object? Label(object? value, ColumnName source)
    {
        if (value is null or DBNull) return value;
        var text = value switch
        {
            byte[] bytes => Convert.ToHexString(bytes),
            DateTime d => d.ToString("O", CultureInfo.InvariantCulture),
            DateTimeOffset d => d.ToString("O", CultureInfo.InvariantCulture),
            TimeOnly t => t.ToString("O", CultureInfo.InvariantCulture),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
        };
        var column = $"{source.Table}.{source.Column}".ToUpperInvariant();
        var hash = HMACSHA256.HashData(LabelKey, Encoding.UTF8.GetBytes(column + "\0" + text));
        return "masked-" + string.Concat(hash.Take(20).Select(b => (char)('a' + b % 26)));
    }

    private static object? Partial(object? value, List<Recognizer> recognizers)
    {
        if (value is null or DBNull) return value;
        // Numbers, dates and binary have no safe part to show.
        if (value is not string text) return "****";

        // A value the scan fully redacts stays fully redacted.
        if (ScanText(text, recognizers).Contains("REDACTED]", StringComparison.Ordinal)) return Redacted;

        var at = text.IndexOf('@');
        if (at > 0 && at == text.LastIndexOf('@') && !text.Any(char.IsWhiteSpace))
            return text[0] + "***" + text[at..];

        var trimmed = text.TrimEnd();
        var keep = trimmed.Length >= 8 ? 4 : trimmed.Length >= 5 ? 2 : 0;
        return new string('*', Math.Max(trimmed.Length - keep, 4)) + trimmed[(trimmed.Length - keep)..];
    }

    private static object? Scan(object? value, List<Recognizer> recognizers)
    {
        switch (value)
        {
            case null or DBNull or bool or DateTime or DateTimeOffset or DateOnly or TimeOnly or TimeSpan or Guid
                or byte or sbyte or short or ushort or int:
                return value;
            case string text:
                return ScanText(text, recognizers);
            case uint or long or ulong or decimal or float or double:
            {
                // Identity numbers are sometimes stored as numbers. Only whole numbers can be one, and
                // phone-like amounts are left alone.
                var number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                if (!(Math.Abs(number) < 1e16) || number != Math.Truncate(number)) return value;
                var digits = Convert.ToDecimal(value, CultureInfo.InvariantCulture)
                    .ToString("0", CultureInfo.InvariantCulture);
                var scanned = ScanText(digits, recognizers.Where(r => r.Numeric));
                return scanned == digits ? value : scanned;
            }
            case byte[]:
                return "[binary]";
            default:
                return ScanText(Convert.ToString(value, CultureInfo.InvariantCulture) ?? "", recognizers);
        }
    }

    private static string ScanText(string text, IEnumerable<Recognizer> recognizers)
    {
        try
        {
            foreach (var recognizer in recognizers)
                if (recognizer.CouldMatch(text))
                    text = recognizer.Pattern.Replace(text, m => recognizer.Replace(m.Value));
            return text;
        }
        catch (RegexMatchTimeoutException)
        {
            return Redacted;
        }
    }

    private static string KeepLast4(string value) => new string('*', value.Length - 4) + value[^4..];

    private static readonly int[,] Product =
    {
        { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9 }, { 1, 2, 3, 4, 0, 6, 7, 8, 9, 5 }, { 2, 3, 4, 0, 1, 7, 8, 9, 5, 6 },
        { 3, 4, 0, 1, 2, 8, 9, 5, 6, 7 }, { 4, 0, 1, 2, 3, 9, 5, 6, 7, 8 }, { 5, 9, 8, 7, 6, 0, 4, 3, 2, 1 },
        { 6, 5, 9, 8, 7, 1, 0, 4, 3, 2 }, { 7, 6, 5, 9, 8, 2, 1, 0, 4, 3 }, { 8, 7, 6, 5, 9, 3, 2, 1, 0, 4 },
        { 9, 8, 7, 6, 5, 4, 3, 2, 1, 0 },
    };

    private static readonly int[,] Permutation =
    {
        { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9 }, { 1, 5, 7, 6, 2, 8, 3, 0, 9, 4 }, { 5, 8, 0, 3, 7, 9, 6, 1, 4, 2 },
        { 8, 9, 1, 6, 0, 4, 3, 5, 2, 7 }, { 9, 4, 5, 3, 1, 2, 6, 8, 7, 0 }, { 4, 2, 8, 6, 5, 7, 3, 9, 0, 1 },
        { 2, 7, 9, 3, 8, 0, 6, 4, 1, 5 }, { 7, 0, 4, 6, 9, 1, 3, 2, 5, 8 },
    };

    private static bool Verhoeff(string value)
    {
        var check = 0;
        var position = 0;
        for (var i = value.Length - 1; i >= 0; i--)
        {
            if (!char.IsDigit(value[i])) continue;
            check = Product[check, Permutation[position++ % 8, (int)char.GetNumericValue(value[i])]];
        }
        return check == 0;
    }
}
