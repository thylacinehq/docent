using System.Text;
using Docent.Core;
using Npgsql;

namespace Docent.Postgres;

/// <summary>
/// Proves the login cannot write by asking the server what it is, what it belongs to, what it owns and
/// what it may do. Anything beyond reading, or any check that fails, is unsafe.
/// </summary>
public sealed class PostgresPreflight(string connectionString, Policy? policy = null) : IPreflight
{
    private const string Me = "(SELECT oid FROM pg_catalog.pg_roles WHERE rolname = current_user)";

    // Each query returns one text column, one row per problem.
    private static readonly (string Name, string Sql)[] RoleChecks =
    [
        ("role attributes", """
            SELECT 'the role has ' || x.attribute FROM pg_catalog.pg_roles r
            CROSS JOIN LATERAL (VALUES ('SUPERUSER', r.rolsuper), ('CREATEROLE', r.rolcreaterole),
                ('CREATEDB', r.rolcreatedb), ('REPLICATION', r.rolreplication), ('BYPASSRLS', r.rolbypassrls)) x(attribute, held)
            WHERE r.rolname = current_user AND x.held
            UNION ALL SELECT 'the session logged in as ' || session_user || ' and runs as ' || current_user
            WHERE session_user <> current_user
            """),
        // Membership counts even without INHERIT, since SET ROLE takes the rights on.
        ("role memberships", $"""
            WITH RECURSIVE member(id) AS (
                SELECT roleid FROM pg_catalog.pg_auth_members WHERE member = {Me}
                UNION SELECT m.roleid FROM pg_catalog.pg_auth_members m JOIN member ON m.member = member.id)
            SELECT 'member of role ' || r.rolname FROM member JOIN pg_catalog.pg_roles r ON r.oid = member.id
            """),
        // Owners can drop and grant without any entry in a privilege list.
        ("ownership", $"""
            SELECT 'owns ' || CASE WHEN s.dbid IN (0, (SELECT oid FROM pg_catalog.pg_database WHERE datname = current_database()))
                    THEN (SELECT i.type || ' ' || i.identity FROM pg_catalog.pg_identify_object(s.classid, s.objid, s.objsubid) i)
                    ELSE 'an object in database ' || (SELECT datname FROM pg_catalog.pg_database d WHERE d.oid = s.dbid) END
            FROM pg_catalog.pg_shdepend s
            WHERE s.refclassid = 'pg_catalog.pg_authid'::pg_catalog.regclass AND s.refobjid = {Me} AND s.deptype = 'o'
            """),
        ("database rights", """
            SELECT 'has ' || p || ' on database ' || d.datname FROM pg_catalog.pg_database d
            CROSS JOIN (VALUES ('CREATE'), ('TEMPORARY')) x(p)
            WHERE d.datallowconn AND pg_catalog.has_database_privilege(d.oid, p)
              AND (p = 'CREATE' OR d.datname = current_database())
            """),
        ("tablespaces", """
            SELECT 'has CREATE on tablespace ' || spcname FROM pg_catalog.pg_tablespace
            WHERE pg_catalog.has_tablespace_privilege(oid, 'CREATE')
            """),
        ("server settings", """
            SELECT 'may change the server setting ' || parname FROM pg_catalog.pg_parameter_acl
            WHERE pg_catalog.has_parameter_privilege(parname, 'SET') OR pg_catalog.has_parameter_privilege(parname, 'ALTER SYSTEM')
            """),
    ];

    // Run in every database the login can open.
    private static (string Name, string Sql)[] ObjectChecks(int version) =>
    [
        ("schema rights", """
            SELECT 'has CREATE on schema ' || nspname FROM pg_catalog.pg_namespace
            WHERE nspname !~ '^pg_(temp|toast)' AND pg_catalog.has_schema_privilege(oid, 'CREATE')
            """),
        ("table rights", $"""
            SELECT 'has ' || x.p || ' on ' || n.nspname || '.' || k.relname
            FROM pg_catalog.pg_class k JOIN pg_catalog.pg_namespace n ON n.oid = k.relnamespace
            CROSS JOIN (VALUES ('INSERT'), ('UPDATE'), ('DELETE'), ('TRUNCATE'), ('REFERENCES'), ('TRIGGER'),
                ('SELECT WITH GRANT OPTION'){(version >= 17 ? ", ('MAINTAIN')" : "")}) x(p)
            WHERE k.relkind IN ('r', 'p', 'v', 'm', 'f') AND n.nspname !~ '^pg_(temp|toast)'
              AND pg_catalog.has_table_privilege(k.oid, x.p)
              -- Updating pg_settings is SET, which every role may do.
              AND NOT (n.nspname = 'pg_catalog' AND k.relname = 'pg_settings' AND x.p = 'UPDATE')
            """),
        ("column rights", """
            SELECT 'has ' || x.p || ' on columns of ' || n.nspname || '.' || k.relname
            FROM pg_catalog.pg_class k JOIN pg_catalog.pg_namespace n ON n.oid = k.relnamespace
            CROSS JOIN (VALUES ('INSERT'), ('UPDATE'), ('REFERENCES')) x(p)
            WHERE k.relkind IN ('r', 'p', 'v', 'm', 'f') AND n.nspname !~ '^pg_(temp|toast)'
              AND NOT (n.nspname = 'pg_catalog' AND k.relname = 'pg_settings')
              AND pg_catalog.has_any_column_privilege(k.oid, x.p) AND NOT pg_catalog.has_table_privilege(k.oid, x.p)
            """),
        ("sequence rights", """
            SELECT 'can advance sequence ' || n.nspname || '.' || k.relname
            FROM pg_catalog.pg_class k JOIN pg_catalog.pg_namespace n ON n.oid = k.relnamespace
            WHERE CASE WHEN k.relkind = 'S' THEN pg_catalog.has_sequence_privilege(k.oid, 'USAGE, UPDATE') ELSE false END
            """),
        // EXECUTE is granted to PUBLIC on every new function, and such a function runs as its owner.
        ("security definer functions", """
            SELECT 'can run the SECURITY DEFINER function ' || p.oid::pg_catalog.regprocedure::text
                   || ' (REVOKE EXECUTE ON FUNCTION ' || p.oid::pg_catalog.regprocedure::text || ' FROM PUBLIC)'
            FROM pg_catalog.pg_proc p
            WHERE p.prosecdef AND p.prorettype NOT IN ('pg_catalog.trigger'::pg_catalog.regtype,
                    'pg_catalog.event_trigger'::pg_catalog.regtype)
              AND pg_catalog.has_function_privilege(p.oid, 'EXECUTE')
            """),
        ("connections to other servers", """
            SELECT 'can run ' || p.oid::pg_catalog.regprocedure::text || ', which opens its own connections'
            FROM pg_catalog.pg_proc p
            WHERE p.proname ~ '^dblink' AND p.prolang IN (SELECT oid FROM pg_catalog.pg_language WHERE lanname = 'c')
              AND pg_catalog.has_function_privilege(p.oid, 'EXECUTE')
            UNION ALL
            SELECT 'has USAGE on foreign server ' || srvname FROM pg_catalog.pg_foreign_server
            WHERE pg_catalog.has_server_privilege(oid, 'USAGE')
            UNION ALL
            SELECT 'has USAGE on foreign data wrapper ' || fdwname FROM pg_catalog.pg_foreign_data_wrapper
            WHERE pg_catalog.has_foreign_data_wrapper_privilege(oid, 'USAGE')
            """),
        ("untrusted languages", """
            SELECT 'has USAGE on the untrusted language ' || lanname FROM pg_catalog.pg_language
            WHERE NOT lanpltrusted AND lanname NOT IN ('internal', 'c') AND pg_catalog.has_language_privilege(oid, 'USAGE')
            """),
        ("large objects", $"""
            SELECT 'can write large object ' || l.oid::text FROM pg_catalog.pg_largeobject_metadata l
            CROSS JOIN LATERAL pg_catalog.aclexplode(l.lomacl) a
            WHERE a.privilege_type = 'UPDATE' AND a.grantee IN (0, {Me})
            """),
        ("default privileges", $"""
            SELECT 'new objects will give ' || CASE a.grantee WHEN 0 THEN 'PUBLIC' ELSE 'this role' END
                   || ' ' || a.privilege_type || ' (ALTER DEFAULT PRIVILEGES of role ' || r.rolname || ')'
            FROM pg_catalog.pg_default_acl d JOIN pg_catalog.pg_roles r ON r.oid = d.defaclrole
            CROSS JOIN LATERAL pg_catalog.aclexplode(d.defaclacl) a
            WHERE a.grantee IN (0, {Me})
              AND CASE d.defaclobjtype WHEN 'r' THEN a.privilege_type <> 'SELECT'
                    WHEN 'S' THEN a.privilege_type <> 'SELECT'
                    WHEN 'n' THEN a.privilege_type = 'CREATE'
                    WHEN 'L' THEN a.privilege_type = 'UPDATE'
                    ELSE false END
            """),
    ];

    // Built-in functions that write or reach the server's files. Only checked where Docent connects.
    private static readonly (string Name, string Sql) Builtins = ("built-in functions", """
        SELECT 'can run ' || p.oid::pg_catalog.regprocedure::text
        FROM pg_catalog.pg_proc p
        WHERE p.pronamespace = 'pg_catalog'::pg_catalog.regnamespace AND p.proname IN
            ('lo_creat', 'lo_create', 'lo_from_bytea', 'lo_put', 'lowrite', 'lo_truncate', 'lo_truncate64', 'lo_unlink',
             'lo_import', 'lo_export', 'pg_read_file', 'pg_read_binary_file', 'pg_ls_dir', 'pg_reload_conf',
             'pg_rotate_logfile')
          AND pg_catalog.has_function_privilege(p.oid, 'EXECUTE')
        """);

    public async Task<PreflightReport> CheckAsync(CancellationToken ct)
    {
        var findings = new List<string>();
        var notes = new List<string>();
        var identity = "identity unknown";
        var checkedDatabases = new List<string>();

        async Task Run(NpgsqlConnection connection, string check, string sql, List<string> into, string prefix)
        {
            try
            {
                var rows = await connection.ReadAsync(sql, r => r.IsDBNull(0) ? "unnamed permission" : r.GetString(0), ct);
                into.AddRange(rows.Select(r => prefix + r));
            }
            catch (Exception e) when (e is NpgsqlException or InvalidOperationException)
            {
                into.Add($"{prefix}could not check {check}{Number(e)}");
            }
        }

        try
        {
            var settings = Sql.Settings(connectionString);
            await using var connection = await Open(settings, ct);
            var version = connection.PostgreSqlVersion.Major;

            identity = (await connection.ReadAsync(
                "SELECT 'role ' || current_user || ', database ' || current_database() || ', PostgreSQL ' "
                + "|| current_setting('server_version')", r => r.GetString(0), ct))[0];
            if (version < 15) findings.Add($"PostgreSQL {version} is not supported; 15 or newer is needed");

            foreach (var (name, sql) in RoleChecks.Concat(ObjectChecks(version)).Append(Builtins))
                await Run(connection, name, sql, findings, "");

            var others = await connection.ReadAsync("""
                SELECT datname::text FROM pg_catalog.pg_database
                WHERE datname <> current_database() AND datallowconn AND pg_catalog.has_database_privilege(oid, 'CONNECT')
                ORDER BY 1
                """, r => r.GetString(0), ct);
            foreach (var database in others)
            {
                try
                {
                    settings.Database = database;
                    await using var other = await Open(settings, ct);
                    checkedDatabases.Add(database);
                    foreach (var (name, sql) in ObjectChecks(version))
                        await Run(other, name, sql, findings, $"[{database}] ");
                }
                // 28000: pg_hba.conf keeps this login out of that database.
                catch (PostgresException e) when (e.SqlState == "28000")
                {
                    notes.Add($"database {database} was not checked: the server refuses this login there");
                }
                catch (Exception e) when (e is NpgsqlException or InvalidOperationException)
                {
                    findings.Add($"[{database}] could not connect to check it{Number(e)}");
                }
            }

            await Run(connection, "temporary tables elsewhere", """
                SELECT 'can create temporary tables in database ' || datname FROM pg_catalog.pg_database
                WHERE datname <> current_database() AND datallowconn
                  AND pg_catalog.has_database_privilege(oid, 'CONNECT') AND pg_catalog.has_database_privilege(oid, 'TEMPORARY')
                """, notes, "");
            await Run(connection, "row level security", """
                SELECT 'row level security is on for ' || oid::pg_catalog.regclass::text
                FROM pg_catalog.pg_class WHERE relrowsecurity
                """, notes, "");
            await Run(connection, "encryption", """
                SELECT 'the connection is not encrypted (use SSL Mode=VerifyFull for a remote server)'
                FROM pg_catalog.pg_stat_ssl WHERE pid = pg_catalog.pg_backend_pid() AND NOT ssl
                """, notes, "");
            if (policy is not null)
                await Run(connection, "the database's rights against the config", StillReadable(policy), notes, "");
        }
        catch (Exception e) when (e is NpgsqlException or InvalidOperationException or ArgumentException or FormatException)
        {
            // The message may name the server or repeat part of the connection string.
            findings.Add($"could not connect or run the checks{Number(e)}");
            if (PostgresQueryRunner.CertificateHint(e) is { } hint) findings.Add(hint);
        }

        var safe = findings.Count == 0;
        var text = new StringBuilder()
            .AppendLine("Docent permission check")
            .AppendLine(identity)
            .AppendLine()
            .AppendLine(safe
                ? "SAFE: no permission to write, escalate or act as another role was found."
                : $"UNSAFE: {findings.Count} problem(s). Docent will not serve with this login.");
        foreach (var finding in findings) text.Append("  - ").AppendLine(finding);
        if (checkedDatabases.Count > 0)
            text.AppendLine().AppendLine("Also checked: " + string.Join(", ", checkedDatabases));
        if (notes.Count > 0)
        {
            text.AppendLine().AppendLine("Notes (not blocking):");
            foreach (var note in notes) text.Append("  - ").AppendLine(note);
        }
        text.AppendLine().AppendLine("Not covered: built-in functions in other databases, what a login can do without "
            + "a stored right (advisory locks, NOTIFY, logical messages), and permissions changed after this check.");

        return new PreflightReport(safe, findings, text.ToString());
    }

    // An empty search_path, so nothing the database owner created can stand in for a catalog name.
    private static async Task<NpgsqlConnection> Open(NpgsqlConnectionStringBuilder settings, CancellationToken ct)
    {
        var connection = new NpgsqlConnection(settings.ConnectionString);
        try
        {
            await connection.OpenAsync(ct);
            await connection.ExecuteAsync("SET search_path = ''; SET default_transaction_read_only = on", ct);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    // Not about writing: whether the database itself still refuses what the config denies.
    private static string StillReadable(Policy policy) => $"""
        SELECT 'denied in the config but the login can still read ' || d.rel::pg_catalog.regclass::text
               || COALESCE('.' || a.attname, '') || ' (run the login script again)'
        FROM ({Denials.Closure(Denials.Of(policy.DenyTables, policy.DenyColumns))}) d
        LEFT JOIN pg_catalog.pg_attribute a ON a.attrelid = d.rel AND a.attnum = d.col
        WHERE CASE WHEN d.col = 0 THEN pg_catalog.has_any_column_privilege(d.rel, 'SELECT')
                   ELSE pg_catalog.has_column_privilege(d.rel, d.col::int2, 'SELECT') END
        """;

    private static string Number(Exception e) => e is PostgresException p ? $" (PostgreSQL error {p.SqlState})" : "";
}
