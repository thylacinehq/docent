using System.Text.RegularExpressions;
using Docent.Core;
using MySqlConnector;

namespace Docent.MySql;

internal sealed record View(TableName Name, bool Definer)
{
    /// <summary>The SHOW CREATE VIEW text, every name qualified. Null without SHOW VIEW.</summary>
    public string? Definition { get; init; }
}

/// <summary>
/// A <c>SQL SECURITY DEFINER</c> view reads with its owner's rights, so a grant on the view is the only
/// thing the server checks. Such a view is safe for this login only if the login could run the view's own
/// SELECT by itself, and so could the same for every view under it. The server is asked, with EXPLAIN,
/// which checks every privilege and runs nothing.
/// </summary>
internal sealed partial class Views
{
    [GeneratedRegex(@"\ACREATE .*? SQL SECURITY (?:DEFINER|INVOKER) VIEW (?:`(?:[^`]|``)*`\.)?`(?:[^`]|``)*` (?:\((?:`(?:[^`]|``)*`,?)*\) )?AS (?<body>.*?)(?: WITH (?:CASCADED |LOCAL )?CHECK OPTION)?\z",
        RegexOptions.Singleline)]
    private static partial Regex Header();

    private readonly MySqlConnection _connection;
    private readonly ILookup<TableName, TableName> _reads;
    private readonly Dictionary<TableName, string?> _problems = [];

    public IReadOnlyDictionary<TableName, View> All { get; }

    private Views(MySqlConnection connection, Dictionary<TableName, View> all, ILookup<TableName, TableName> reads)
    {
        _connection = connection;
        All = all;
        _reads = reads;
    }

    /// <summary>What the view reads directly: tables and views.</summary>
    public IEnumerable<TableName> Reads(TableName view) => _reads[view];

    /// <summary>The connection must have no default database, so definitions come out fully qualified.</summary>
    public static async Task<Views> LoadAsync(MySqlConnection connection, CancellationToken ct)
    {
        // Two names differing only by case collapse here; the catalog leaves both out.
        var all = new Dictionary<TableName, View>();
        foreach (var view in await connection.ReadAsync($"""
            SELECT TABLE_SCHEMA, TABLE_NAME, SECURITY_TYPE FROM information_schema.VIEWS
            WHERE TABLE_SCHEMA NOT IN {Connections.SystemList}
            """, r => new View(new(r.GetString(0), r.GetString(1)), r.GetString(2) != "INVOKER"), ct))
            all[view.Name] = view;

        foreach (var view in all.Values.ToList())
        {
            try
            {
                var text = await connection.ReadAsync(
                    "SHOW CREATE VIEW " + Connections.Quote(view.Name.Schema, view.Name.Name), r => r.GetString(1), ct);
                all[view.Name] = view with { Definition = text.SingleOrDefault() };
            }
            catch (MySqlException) { } // No SHOW VIEW, or no SELECT: it stays without a definition.
        }

        var reads = (await connection.ReadAsync($"""
            SELECT VIEW_SCHEMA, VIEW_NAME, TABLE_SCHEMA, TABLE_NAME FROM information_schema.VIEW_TABLE_USAGE
            WHERE VIEW_SCHEMA NOT IN {Connections.SystemList}
            """, r => (View: new TableName(r.GetString(0), r.GetString(1)),
                Read: new TableName(r.GetString(2), r.GetString(3))), ct))
            .ToLookup(r => r.View, r => r.Read);

        return new(connection, all, reads);
    }

    /// <summary>Null if safe for this login, otherwise why not.</summary>
    public async Task<string?> ProblemAsync(TableName name, CancellationToken ct)
    {
        if (_problems.TryGetValue(name, out var known)) return known;
        _problems[name] = "its references are circular";
        return _problems[name] = await Check(All[name], ct);
    }

    private async Task<string?> Check(View view, CancellationToken ct)
    {
        var body = view.Definition is { } text && Header().Match(text) is { Success: true } match
            ? match.Groups["body"].Value
            : null;
        if (view.Definer && body is null) return "its definition is not visible";
        // Some of these show sampled column values, and a definer view would read them as its owner.
        if (body is not null && Connections.SystemDatabases.Any(s =>
                body.Contains($"`{s}`.", StringComparison.OrdinalIgnoreCase)))
            return "it reads a system database";

        try
        {
            // An invoker view is checked by the server against this login, so asking for all of it is enough.
            await _connection.ExecuteAsync("EXPLAIN " + (view.Definer
                ? body
                : "SELECT * FROM " + Connections.Quote(view.Name.Schema, view.Name.Name)), ct);
        }
        catch (MySqlException e)
        {
            return $"this login cannot run its SELECT by itself (MySQL error {e.Number})";
        }

        // The server stops checking this login below a definer view, so every view underneath is checked here.
        foreach (var read in _reads[view.Name])
            if (All.ContainsKey(read) && await ProblemAsync(read, ct) is { } problem)
                return $"it reads {read}, and {problem}";
        return null;
    }
}
