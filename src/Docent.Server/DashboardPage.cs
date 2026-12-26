using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Docent.Core;

namespace Docent.Server;

/// <summary>
/// The page itself: one file, no script, nothing fetched. SQL, reasons and client names are chosen by
/// whoever drives the AI, so every piece of text goes through <see cref="H"/>.
/// </summary>
internal static partial class DashboardPage
{
    /// <summary>Also how the command recognises a file it may overwrite.</summary>
    public const string Start = "<!doctype html>\n<!-- docent dashboard -->\n";
    public const int RefreshSeconds = 3;
    private const int MaxSql = 700, MaxSqlLines = 14, MaxText = 300;

    /// <summary>A checkout with CRLF line ends would otherwise change the hash the browser computes.</summary>
    private static readonly string Css = Style.ReplaceLineEndings("\n");

    public static readonly string ContentSecurityPolicy =
        "default-src 'none'; style-src 'sha256-" + Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(Css)))
        + "'; base-uri 'none'; form-action 'none'";

    /// <summary>
    /// HTML-encodes, after writing out characters that are invisible or reorder text (bidi overrides,
    /// zero-width, controls), so the screen shows what is really there.
    /// </summary>
    internal static string H(string text)
    {
        var visible = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            var hidden = rune.Value is not ('\n' or '\t') && Rune.GetUnicodeCategory(rune) is
                UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator
                or UnicodeCategory.ParagraphSeparator or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned;
            if (hidden) visible.Append(CultureInfo.InvariantCulture, $"\\u{{{rune.Value:X4}}}");
            else visible.Append(rune);
        }
        return WebUtility.HtmlEncode(visible.ToString());
    }

    public static string Render(DashboardData data, DateTimeOffset now, bool live, TimeZoneInfo? zone = null)
    {
        zone ??= TimeZoneInfo.Local;
        var html = new StringBuilder(Start);
        void Add(string text) => html.Append(text).Append('\n');
        string When(DateTimeOffset t, string format) =>
            TimeZoneInfo.ConvertTime(t, zone).ToString(format, CultureInfo.InvariantCulture);

        Add("<html lang=\"en\"><head><meta charset=\"utf-8\">");
        Add($"<meta http-equiv=\"Content-Security-Policy\" content=\"{ContentSecurityPolicy}\">");
        Add("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">");
        Add("<meta name=\"referrer\" content=\"no-referrer\">");
        if (live) Add($"<meta http-equiv=\"refresh\" content=\"{RefreshSeconds}\">");
        Add("<title>Docent activity</title>");
        html.Append("<style>").Append(Css).Append("</style></head>\n");

        var (state, headline, detail) = Verdict(data);
        Add($"<body class=\"{state}\">");
        Add("<header>");
        Add("<p class=\"mast\"><b>Docent</b> what the AI asked the database</p>");
        Add($"<p class=\"asof\">{(live ? "<span class=\"live\">Live</span> " : "Not updating. ")}"
            + $"Checked {When(now, "d MMM yyyy, HH:mm:ss")} (UTC{When(now, "zzz")})</p>");
        Add("</header>");
        Add("<div class=\"top\">");
        Add($"<section class=\"verdict\"><h1>{headline}</h1><p>{detail}</p></section>");

        Add("<section class=\"tally\" aria-label=\"Totals\">");
        Add($"<p class=\"ran\"><strong>{data.Queries}</strong> {(data.Queries == 1 ? "query" : "queries")} allowed"
            + (data.Failed > 0 ? $"<small>{data.Failed} of them did not finish</small>" : "") + "</p>");
        Add($"<p class=\"{(data.Refused > 0 ? "no" : "look")}\"><strong>{data.Refused}</strong> refused</p>");
        Add($"<p class=\"look\"><strong>{data.Lookups}</strong> {(data.Lookups == 1 ? "look-up" : "look-ups")}"
            + "<small>table and column names only</small></p>");
        if (data.Unreadable > 0) Add($"<p class=\"no\"><strong>{data.Unreadable}</strong> unreadable</p>");
        Add("</section></div>");

        Add("<main>");
        Add("<section class=\"register\"><h2>Activity, newest first</h2>");
        if (data.Lines > data.Rows.Count)
            Add($"<p class=\"note\">The newest {data.Rows.Count} of {data.Lines} entries. The totals count all of them.</p>");
        if (data.Rows.Count == 0) Add("<p class=\"note\">Nothing has been asked yet.</p>");
        Add("<ol>");
        foreach (var row in data.Rows) Add(Entry(row, When));
        Add("</ol></section>");
        Add(Protection(data.Policy, data.Engine));
        Add("</main></body></html>");
        return html.ToString();
    }

    private static (string State, string Headline, string Detail) Verdict(DashboardData data) => data.Audit switch
    {
        null => ("empty", "No activity yet.", "There is no audit log for this configuration."),
        { Ok: true, Entries: 0 } => ("empty", "No activity yet.", "The audit log is empty."),
        { Ok: true } a => ("intact", "The record is intact.",
            $"All {a.Entries} entries are chained to one another; none has been edited, removed or moved. "
            + $"<span class=\"fine\">Latest fingerprint <code>{H(a.HeadHash[..16])}</code>. Fingerprints are not signed: "
            + "someone able to rewrite the log and its .head file could rebuild them.</span>"),
        var a => ("broken",
            a.Message.StartsWith("TAMPERED", StringComparison.Ordinal) ? "The record has been altered."
                : a.Message.StartsWith("TRUNCATED", StringComparison.Ordinal) ? "Part of the record is missing."
                : "The record cannot be verified.",
            $"<span class=\"why\">{H(a.Message)}</span> Entries marked “not verified” below cannot be trusted."),
    };

    private static string Entry(DashboardRow row, Func<DateTimeOffset, string, string> when)
    {
        var unverified = row.Verified ? "" : " unverified";
        var flag = row.Verified ? "" : "<span class=\"flag\">not verified</span>";
        if (row.Entry is not { } e)
            return $"<li class=\"no{unverified}\"><p class=\"head\"><b class=\"mark\">Unreadable</b>{flag}</p>"
                + $"<p class=\"say\">Line {row.Line} of the log cannot be read.</p></li>";

        var lookup = Dashboard.IsLookup(e.Sql);
        var (kind, mark) = !e.Allowed ? ("no", "Refused")
            : e.Reason is not null ? ("fail", "Not finished")
            : lookup ? ("look", "Look-up")
            : ("ran", "Allowed");
        var item = new StringBuilder($"<li class=\"{kind}{unverified}\">");
        item.Append($"<p class=\"head\"><b class=\"mark\">{mark}</b>")
            .Append($"<time>{when(e.Time, "HH:mm:ss")} <span>{when(e.Time, "d MMM")}</span></time>")
            .Append($"<span class=\"who\">{H(Clip(e.Client, MaxText))}</span>{flag}</p>");

        if (lookup && e.Reason is null)
        {
            var what = e.Sql.StartsWith("-- describe_table ", StringComparison.Ordinal) ? "column" : "table";
            return item.Append($"<p class=\"did\">{H(Clip(Lookup(e.Sql), MaxText))} ")
                .Append($"<span>{e.Rows} {what}{(e.Rows == 1 ? "" : "s")} named</span></p></li>").ToString();
        }

        if (e.Reason is not null)
            item.Append($"<p class=\"say\">{H(Plain(e.Allowed, e.Reason))}</p>")
                .Append($"<p class=\"exact\">Docent’s words: {H(Clip(e.Reason, MaxText))}</p>");

        if (lookup) item.Append($"<p class=\"did\">{H(Clip(Lookup(e.Sql), MaxText))}</p>");
        else
        {
            var (sql, cut) = Shorten(e.Sql);
            item.Append($"<pre dir=\"ltr\">{H(sql)}</pre>");
            if (cut) item.Append("<p class=\"exact\">Shortened here. The audit log holds the full text.</p>");
        }

        item.Append("<p class=\"facts\">");
        if (!lookup && e.Tables.Count > 0)
            item.Append($"<span>Tables: {H(Clip(string.Join(", ", e.Tables), MaxText))}</span>");
        if (!e.Allowed) item.Append("<span>Nothing was returned</span>");
        else if (e.Reason is null)
        {
            item.Append($"<span>{e.Rows} {(e.Rows == 1 ? "row" : "rows")}</span><span>{e.DurationMs} ms</span>");
        }
        return item.Append("</p></li>").ToString();
    }

    private static string Lookup(string sql)
    {
        const string describe = "-- describe_table ", list = "-- list_tables";
        if (sql.StartsWith(describe, StringComparison.Ordinal)) return $"Columns of {sql[describe.Length..]}";
        var rest = sql[list.Length..].Trim();
        return rest.Length == 0 ? "List of tables" : $"List of tables ({rest})";
    }

    /// <summary>
    /// The gate's reasons in everyday words. Patterns are anchored at the start, because the rest of a
    /// reason can quote names taken from the SQL.
    /// </summary>
    internal static string Plain(bool allowed, string reason)
    {
        if (allowed) return "The query passed the rules, but it did not finish.";
        bool Is(string pattern) => Regex.IsMatch(reason, "^(?:" + pattern + ")", RegexOptions.CultureInvariant);
        if (Is("only SELECT|exactly one statement|SELECT INTO|variable|COMPUTE|temporary tables"))
            return "It was not a single, plain read. Only reading is allowed.";
        if (Is(@"table '.*' is restricted$")) return "It asked for a table that is off limits.";
        if (Is(@"column '.*' is restricted \(|\* includes the restricted|restricted column "))
            return "It asked for a column that is off limits.";
        if (Is("masked|free-text|PIVOT over|with allow_group_by_masked"))
            return "It tried to use a protected column to filter, sort or calculate. Protected columns can only be shown.";
        if (Is("No such table")) return "It asked about a table that is off limits or does not exist.";
        if (Is("unknown table or view")) return "It named a table that is not available.";
        if (Is("system schemas")) return "It tried to read the database’s internal tables.";
        if (Is("database and |database names")) return "It tried to reach another database or server.";
        if (Is("NOLOCK")) return "It asked to read unsaved data, which the policy does not allow.";
        if (Is("function |table function |method ")) return "It used a database function that is not on the allowed list.";
        if (Is("could not parse|unknown column|write |use a plain|'.*' (?:is ambiguous|cannot be matched)|column '.*' is ambiguous"))
            return "The query was not written in a way Docent can check.";
        return "Docent could not confirm the query was safe, so it did not run.";
    }

    private static string Protection(Policy p, Engine engine)
    {
        var s = new StringBuilder("<aside><h2>What is protected</h2>");
        void Group(string title, string meaning, int count, IEnumerable<string> items)
        {
            s.Append($"<h3>{title} <span>{count}</span></h3><p class=\"note\">{meaning}</p>");
            if (count == 0) s.Append("<p class=\"none\">None listed.</p>");
            else s.Append("<ul>").AppendJoin("", items.Select(i => $"<li>{i}</li>")).Append("</ul>");
        }
        void Columns(string title, string meaning, IReadOnlyList<ColumnName> columns) =>
            Group(title, meaning, columns.Count, columns.GroupBy(c => c.Table).Select(g =>
                $"<code><b>{H(g.Key.ToString())}</b></code> <code>{H(string.Join(", ", g.Select(c => c.Column)))}</code>"));

        Group("Closed tables", "The AI cannot see or query them, or views over them.", p.DenyTables.Count,
            p.DenyTables.Select(t => $"<code>{H(t.ToString())}</code>"));
        Columns("Closed columns", "Any query that mentions one is refused.", p.DenyColumns);
        Columns("Masked columns", "Can be listed, but the values arrive hidden.", p.MaskColumns);
        Columns("Free-text columns", "Shown as written, after a scan for ID numbers and contacts. Cannot be searched or reshaped.",
            p.TextColumns);

        s.Append("<h3>Limits</h3><dl>");
        void Limit(string name, string value) => s.Append($"<div><dt>{name}</dt><dd>{value}</dd></div>");
        string N(int n) => n.ToString("N0", CultureInfo.InvariantCulture);
        string Seconds(int ms) => (ms / 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + " s";
        Limit("Rows per query", N(p.MaxRows));
        Limit("Characters per query", N(p.MaxChars));
        Limit("Time per query", Seconds(p.TimeoutMs));
        Limit("Wait for a lock", Seconds(p.LockTimeoutMs));
        Limit("Estimated cost", engine == Engine.MySql ? "no limit (MySQL has none)"
            : p.QueryCostLimit == 0 ? "no limit" : "up to " + N(p.QueryCostLimit));
        if (engine == Engine.SqlServer) Limit("Unsaved data (NOLOCK)", p.AllowNoLock ? "may be read" : "not read");
        Limit("Grouping by masked", p.AllowGroupByMasked ? "allowed" : "not allowed");
        Limit("Scans results for", H(string.Join(", ", p.PiiPacks.Select(x => x == "uae" ? "UAE" : x == "india" ? "Indian" : x).Append("email"))));
        s.Append("</dl><p class=\"note\">From the policy file as it is now; a running server uses the one it started with. "
            + "<code>docent check</code> also lists computed columns that inherit these rules.</p></aside>");
        return s.ToString();
    }

    private static (string Text, bool Cut) Shorten(string sql)
    {
        var lines = sql.ReplaceLineEndings("\n").Trim().Split('\n');
        var text = string.Join('\n', lines.Take(MaxSqlLines));
        var cut = lines.Length > MaxSqlLines || text.Length > MaxSql;
        return (cut ? Clip(text, MaxSql) + " …" : text, cut);
    }

    private static string Clip(string text, int max)
    {
        if (text.Length <= max) return text;
        // Not between the two halves of a surrogate pair.
        return text[..(char.IsHighSurrogate(text[max - 1]) ? max - 1 : max)];
    }
}
