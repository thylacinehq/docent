using System.Text;
using System.Text.RegularExpressions;
using Docent.Core;
using MySqlConnector;

namespace Docent.MySql;

/// <summary>
/// Proves the login cannot write or escalate. Every line of SHOW GRANTS must be a kind of read on a named
/// database or object; anything else, and any check that fails, is unsafe. SHOW GRANTS leaves out what is
/// granted to the anonymous account, which applies to every login, so what the login can see and do is
/// checked as well.
/// </summary>
public sealed partial class MySqlPreflight(string connectionString, Policy? policy = null) : IPreflight
{
    private const string Id = "`(?:[^`]|``)*`";

    [GeneratedRegex(@"\AGRANT (?<privileges>.+?) ON (?:(?<routine>FUNCTION|PROCEDURE) )?(?:(?<global>\*\.\*)|(?<db>" + Id + @")\.(?:(?<all>\*)|(?<object>" + Id
        + @"))) TO " + Id + "@" + Id + @"(?<option> WITH GRANT OPTION)?\z", RegexOptions.Singleline)]
    private static partial Regex Grant();

    [GeneratedRegex(@"\G(?<name>[A-Z_][A-Z_ ]*?)(?: \((?<columns>(?:" + Id + @"(?:, )?)+)\))?(?:, |\z)")]
    private static partial Regex Privilege();

    public async Task<PreflightReport> CheckAsync(CancellationToken ct)
    {
        var findings = new List<string>();
        var notes = new List<string>();
        var identity = "identity unknown";

        async Task Run(string check, Func<Task> work)
        {
            try { await work(); }
            catch (Exception e) when (e is MySqlException or InvalidOperationException or InvalidCastException)
            {
                findings.Add($"could not check {check}{Number(e)}");
            }
        }

        try
        {
            var settings = Connections.Settings(connectionString);
            var database = settings.Database;
            await using var connection = Connections.Create(connectionString, noDatabase: true);
            // Asked first: MariaDB has neither the settings nor the variables that follow.
            await connection.OpenAsync(ct);
            var server = (await connection.ReadAsync("SELECT VERSION()", r => r.GetString(0), ct))[0];
            if (server.Contains("MariaDB", StringComparison.OrdinalIgnoreCase))
            {
                const string refused = "the server is MariaDB, which is not supported: these checks were written for MySQL";
                return new PreflightReport(false, [refused],
                    $"Docent permission check\n\nUNSAFE: Docent will not serve this server.\n  - {refused}\n");
            }

            await connection.ExecuteAsync($"SET SESSION sql_mode = '{MySqlQueryRunner.SqlMode}'", ct);
            await connection.ExecuteAsync("SET SESSION max_execution_time = 30000, lock_wait_timeout = 10", ct);

            var who = (await connection.ReadAsync(
                "SELECT CURRENT_USER(), USER(), VERSION(), IFNULL(@@proxy_user, ''), IFNULL(CURRENT_ROLE(), ''), @@mandatory_roles",
                r => Enumerable.Range(0, 6).Select(i => Convert.ToString(r.GetValue(i)) ?? "").ToArray(), ct))[0];
            identity = $"user {who[0]}, database {database}, MySQL {who[2]}";

            var user = who[0][..Math.Max(0, who[0].LastIndexOf('@'))];
            if (user.Length == 0) findings.Add("logged in as the anonymous account");
            else if (!who[1].StartsWith(user + "@", StringComparison.Ordinal))
                findings.Add("logged in as one user but acting as another (proxy or anonymous account)");
            if (who[3].Length > 0) findings.Add("logged in through a proxy user");
            if (who[4] is not ("NONE" or "")) findings.Add("has active roles");
            if (who[5].Length > 0) findings.Add("the server has mandatory_roles, which every login holds");
            if (!Version.TryParse(who[2].Split('-')[0], out var version) || version < new Version(8, 0, 19))
                findings.Add("the server is older than MySQL 8.0.19");
            if (database.Length == 0 || Connections.SystemDatabases.Contains(database, StringComparer.OrdinalIgnoreCase))
                findings.Add("the connection string must name a Database that is not a system database");

            var granted = new List<(Regex? Database, string Name)>();
            await Run("the grants", async () =>
            {
                foreach (var line in await connection.ReadAsync("SHOW GRANTS", r => r.GetString(0), ct))
                    CheckGrant(line, granted, findings);
            });

            await Run("visible databases", async () =>
            {
                foreach (var schema in await connection.ReadAsync(
                    "SELECT SCHEMA_NAME FROM information_schema.SCHEMATA", r => r.GetString(0), ct))
                    if (schema is not ("information_schema" or "performance_schema")
                        && !granted.Any(g => g.Database?.IsMatch(schema) ?? g.Name == schema))
                        findings.Add($"can see database {schema}, which no grant to this user names "
                            + "(a grant to the anonymous account?)");
            });

            // PRIVILEGES counts what the anonymous account was granted, which SHOW GRANTS does not.
            await Run("column privileges", async () => findings.AddRange(await connection.ReadAsync($"""
                SELECT CONCAT('can write to ', TABLE_SCHEMA, '.', TABLE_NAME, ' (', GROUP_CONCAT(DISTINCT PRIVILEGES SEPARATOR ';'), ')')
                FROM information_schema.COLUMNS
                WHERE TABLE_SCHEMA NOT IN ('information_schema', 'performance_schema')
                  AND (FIND_IN_SET('insert', PRIVILEGES) OR FIND_IN_SET('update', PRIVILEGES))
                GROUP BY TABLE_SCHEMA, TABLE_NAME
                """, r => r.GetString(0), ct)));

            // DELETE has no column privilege, so it is asked for table by table. EXPLAIN runs nothing.
            await Run("delete privileges", async () =>
            {
                var tables = await connection.ReadAsync($"""
                    SELECT TABLE_SCHEMA, TABLE_NAME FROM information_schema.TABLES
                    WHERE TABLE_SCHEMA NOT IN {Connections.SystemList} AND TABLE_TYPE = 'BASE TABLE'
                    """, r => new TableName(r.GetString(0), r.GetString(1)), ct);
                foreach (var table in tables)
                {
                    try
                    {
                        await connection.ExecuteAsync("EXPLAIN DELETE FROM " + Connections.Quote(table.Schema, table.Name), ct);
                        findings.Add($"can delete from {table}");
                    }
                    catch (MySqlException e) when (e.Number is 1142 or 1143) { }
                }
            });

            await Run("routines, triggers and events", async () => findings.AddRange(await connection.ReadAsync("""
                SELECT CONCAT('can run or change routine ', ROUTINE_SCHEMA, '.', ROUTINE_NAME)
                FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA <> 'sys'
                UNION ALL SELECT CONCAT('has TRIGGER on ', EVENT_OBJECT_SCHEMA, '.', EVENT_OBJECT_TABLE)
                FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA <> 'sys'
                UNION ALL SELECT CONCAT('has EVENT on ', EVENT_SCHEMA)
                FROM information_schema.EVENTS
                """, r => r.GetString(0), ct)));

            await Run("views", async () =>
            {
                var readable = (await connection.ReadAsync($"""
                    SELECT DISTINCT TABLE_SCHEMA, TABLE_NAME FROM information_schema.COLUMNS
                    WHERE TABLE_SCHEMA NOT IN {Connections.SystemList} AND FIND_IN_SET('select', PRIVILEGES)
                    """, r => new TableName(r.GetString(0), r.GetString(1)), ct)).ToHashSet();
                var views = await Views.LoadAsync(connection, ct);
                // Only a definer view can give more than the grants do; an invoker view is checked by the server.
                foreach (var view in views.All.Values.Where(v => v.Definer && readable.Contains(v.Name)))
                    if (await views.ProblemAsync(view.Name, ct) is { } problem)
                        findings.Add($"can read view {view.Name}, which runs with its owner's rights: {problem}");
                foreach (var table in await connection.ReadAsync($"""
                    SELECT TABLE_SCHEMA, TABLE_NAME FROM information_schema.TABLES
                    WHERE TABLE_SCHEMA NOT IN {Connections.SystemList} AND ENGINE IN ('FEDERATED', 'MRG_MYISAM')
                    """, r => new TableName(r.GetString(0), r.GetString(1)), ct))
                    if (readable.Contains(table))
                        findings.Add($"can read {table}, a MERGE or federated table that reads past its own privileges");
            });

            // A histogram holds real values, and anyone with any privilege on the table can read it.
            await Run("histograms", async () => findings.AddRange(await connection.ReadAsync("""
                SELECT CONCAT('a histogram exposes values of ', s.SCHEMA_NAME, '.', s.TABLE_NAME, '.', s.COLUMN_NAME,
                              ', which this login cannot read (ANALYZE TABLE ... DROP HISTOGRAM, or run the login script again)')
                FROM information_schema.COLUMN_STATISTICS s
                WHERE NOT EXISTS (SELECT 1 FROM information_schema.COLUMNS c
                    WHERE c.TABLE_SCHEMA = s.SCHEMA_NAME AND c.TABLE_NAME = s.TABLE_NAME AND c.COLUMN_NAME = s.COLUMN_NAME
                      AND FIND_IN_SET('select', c.PRIVILEGES))
                """, r => r.GetString(0), ct)));

            if (policy is not null)
                await Run("the database's grants against the config", () => StillReadable(connection, policy, notes, ct));

            if (settings.SslMode is not (MySqlSslMode.VerifyCA or MySqlSslMode.VerifyFull))
                notes.Add($"SslMode is {settings.SslMode}: the server's certificate is not checked "
                    + "(use SslMode=VerifyFull unless the server is on this machine)");
        }
        catch (Exception e) when (e is MySqlException or InvalidOperationException or ArgumentException or FormatException)
        {
            // The message may name the server or repeat part of the connection string.
            findings.Add($"could not connect or run the checks{Number(e)}");
        }

        var safe = findings.Count == 0;
        var text = new StringBuilder()
            .AppendLine("Docent permission check")
            .AppendLine(identity)
            .AppendLine()
            .AppendLine(safe
                ? "SAFE: no permission to write, execute, alter, read files or impersonate was found."
                : $"UNSAFE: {findings.Count} problem(s). Docent will not serve with this login.");
        foreach (var finding in findings) text.Append("  - ").AppendLine(finding);
        if (notes.Count > 0)
        {
            text.AppendLine().AppendLine("Notes (not blocking):");
            foreach (var note in notes) text.Append("  - ").AppendLine(note);
        }
        text.AppendLine().AppendLine("Not covered: CREATE, ALTER or DROP granted to the anonymous account (queries run in a "
            + "read-only session, which refuses them), loadable functions installed on the server (any login can call "
            + "them), and permissions changed after this check.");

        return new PreflightReport(safe, findings, text.ToString());
    }

    // Anything not recognised is a finding. REFERENCES only allows foreign keys, which need CREATE or ALTER.
    private static void CheckGrant(string line, List<(Regex?, string)> granted, List<string> findings)
    {
        var m = Grant().Match(line);
        if (!m.Success)
        {
            findings.Add(line.Contains("GRANT PROXY ", StringComparison.Ordinal) ? "was granted PROXY: " + line
                : "was granted a role or something else not understood: " + line);
            return;
        }
        if (m.Groups["option"].Success) findings.Add("can grant its rights to others: " + line);
        var text = m.Groups["privileges"].Value;
        if (m.Groups["routine"].Success)
        {
            findings.Add($"has {text} on a routine: {line}");
            return;
        }
        if (m.Groups["global"].Success)
        {
            if (text != "USAGE") findings.Add($"has global privilege {text} (only USAGE is allowed)");
            return;
        }

        var database = m.Groups["db"].Value[1..^1].Replace("``", "`");
        var pattern = m.Groups["all"].Success ? Like(database) : null;
        granted.Add((pattern, database.Replace(@"\_", "_").Replace(@"\%", "%")));
        if (Connections.SystemDatabases.Any(s => pattern?.IsMatch(s) ?? s.Equals(database, StringComparison.OrdinalIgnoreCase)))
            findings.Add("has a grant on a system database: " + line);

        var at = 0;
        while (at < text.Length)
        {
            var p = Privilege().Match(text, at);
            if (!p.Success)
            {
                findings.Add("has a grant that is not understood: " + line);
                return;
            }
            if (p.Groups["name"].Value is not ("SELECT" or "SHOW VIEW" or "REFERENCES" or "USAGE"))
                findings.Add($"has {p.Groups["name"].Value} on {database}.{(m.Groups["all"].Success ? "*" : m.Groups["object"].Value.Trim('`'))}");
            at += p.Length;
        }
    }

    // In a database-level grant, unescaped _ and % are wildcards.
    private static Regex Like(string pattern)
    {
        var regex = new StringBuilder(@"\A");
        for (var i = 0; i < pattern.Length; i++)
        {
            if (pattern[i] == '\\' && i + 1 < pattern.Length) regex.Append(Regex.Escape(pattern[++i].ToString()));
            else regex.Append(pattern[i] switch { '%' => ".*", '_' => ".", var c => Regex.Escape(c.ToString()) });
        }
        return new Regex(regex.Append(@"\z").ToString(), RegexOptions.Singleline);
    }

    // Whether the database itself still refuses what the config denies.
    private static async Task StillReadable(MySqlConnection connection, Policy policy, List<string> notes, CancellationToken ct)
    {
        var readable = await connection.ReadAsync($"""
            SELECT TABLE_SCHEMA, TABLE_NAME, COLUMN_NAME FROM information_schema.COLUMNS
            WHERE TABLE_SCHEMA NOT IN {Connections.SystemList} AND FIND_IN_SET('select', PRIVILEGES)
            """, r => new ColumnName(new(r.GetString(0), r.GetString(1)), r.GetString(2)), ct);
        foreach (var table in policy.DenyTables.Where(t => readable.Any(r => r.Table.Equals(t))))
            notes.Add($"grant too wide: the login can still read {table} (run the login script again)");
        foreach (var column in policy.DenyColumns.Where(c => readable.Any(r =>
                     r.Table.Equals(c.Table) && r.Column.Equals(c.Column, StringComparison.OrdinalIgnoreCase))))
            notes.Add($"grant too wide: the login can still read {column.Table}.{column.Column} (run the login script again)");
    }

    private static string Number(Exception e) => e is MySqlException sql ? $" (MySQL error {sql.Number})" : "";
}
