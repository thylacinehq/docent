using System.Text;
using Docent.Core;
using Microsoft.Data.SqlClient;

namespace Docent.SqlServer;

/// <summary>
/// Proves the login cannot write by reading its effective permissions from the server and
/// comparing them with a short list of harmless ones. Anything else, or any check that fails, is unsafe.
/// </summary>
public sealed class SqlServerPreflight(string connectionString, Policy? policy = null) : IPreflight
{
    // Each query returns one text column, one row per problem.
    private static readonly (string Name, string Sql)[] ServerChecks =
    [
        ("server roles", """
            SELECT N'member of server role ' + name COLLATE DATABASE_DEFAULT FROM sys.login_token
            WHERE type = 'SERVER ROLE' AND name <> N'public'
            UNION
            SELECT N'member of server role ' + r FROM (VALUES
                (N'sysadmin'), (N'serveradmin'), (N'securityadmin'), (N'processadmin'),
                (N'setupadmin'), (N'bulkadmin'), (N'diskadmin'), (N'dbcreator')) x(r)
            WHERE ISNULL(IS_SRVROLEMEMBER(r), 0) = 1
            """),
        ("server permissions", """
            SELECT N'has server permission ' + permission_name COLLATE DATABASE_DEFAULT FROM sys.fn_my_permissions(NULL, 'SERVER')
            WHERE permission_name NOT IN (N'CONNECT SQL', N'VIEW ANY DATABASE')
            """),
        ("server grants", """
            SELECT N'was granted ' + permission_name COLLATE DATABASE_DEFAULT + N' on ' + class_desc COLLATE DATABASE_DEFAULT FROM sys.server_permissions
            WHERE state IN ('G', 'W')
              AND (grantee_principal_id IN (SELECT principal_id FROM sys.login_token) OR grantee_principal_id = 2)
              AND permission_name NOT IN (N'CONNECT SQL', N'VIEW ANY DATABASE')
              AND NOT (permission_name = N'CONNECT' AND class_desc = N'ENDPOINT')
            """),
        ("login impersonation", """
            SELECT N'has ' + x.p + N' on login or server role ' + s.name COLLATE DATABASE_DEFAULT
            FROM sys.server_principals s
            CROSS JOIN (VALUES (N'IMPERSONATE'), (N'ALTER'), (N'CONTROL')) x(p)
            WHERE s.name <> SUSER_SNAME()
              AND HAS_PERMS_BY_NAME(QUOTENAME(s.name),
                    CASE s.type WHEN 'R' THEN 'SERVER ROLE' ELSE 'LOGIN' END, x.p) = 1
            """),
        ("database visibility", """
            SELECT N'cannot list all databases (VIEW ANY DATABASE is missing), so rights elsewhere are unknown'
            WHERE ISNULL(HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW ANY DATABASE'), 0) <> 1
            """),
    ];

    // Not about writing: the gate reads a name without a schema as dbo, so the server must do the same.
    private static readonly (string Name, string Sql)[] SessionChecks =
    [
        ("default schema", """
            SELECT N'default schema is ' + ISNULL(SCHEMA_NAME() COLLATE DATABASE_DEFAULT, N'unknown')
                   + N', but it must be dbo (ALTER USER ... WITH DEFAULT_SCHEMA = dbo)'
            WHERE ISNULL(SCHEMA_NAME(), N'') <> N'dbo'
            """),
        // A login denied this cannot see its own deny row, so the effective right is what gets asked. The login
        // script grants it; without it some of what the login may do is hidden from the checks below.
        ("definition visibility", """
            SELECT N'cannot view definitions in this database, so its rights cannot be checked (GRANT VIEW DEFINITION)'
            WHERE ISNULL(HAS_PERMS_BY_NAME(QUOTENAME(DB_NAME()), 'DATABASE', 'VIEW DEFINITION'), 0) <> 1
            """),
    ];

    // Run in every database the login can open, system databases included.
    private static readonly (string Name, string Sql)[] RoleAndDatabaseChecks =
    [
        ("database roles", """
            SELECT N'member of database role ' + r FROM (VALUES
                (N'db_owner'), (N'db_securityadmin'), (N'db_accessadmin'), (N'db_backupoperator'),
                (N'db_ddladmin'), (N'db_datawriter')) x(r)
            WHERE ISNULL(IS_MEMBER(r), 0) = 1
            """),
        ("database permissions", """
            SELECT N'has database permission ' + permission_name COLLATE DATABASE_DEFAULT FROM sys.fn_my_permissions(NULL, 'DATABASE')
            WHERE permission_name NOT IN (N'CONNECT', N'SELECT', N'VIEW DEFINITION',
                N'VIEW SECURITY DEFINITION', N'VIEW PERFORMANCE DEFINITION',
                N'VIEW ANY COLUMN ENCRYPTION KEY DEFINITION', N'VIEW ANY COLUMN MASTER KEY DEFINITION')
            """),
        // An owner can drop what it owns, and ownership is not listed as a permission.
        ("ownership", """
            SELECT N'owns ' + x.kind + N' ' + x.name FROM (
                SELECT N'type' AS kind, name COLLATE DATABASE_DEFAULT AS name, principal_id FROM sys.types
                UNION ALL SELECT N'assembly', name COLLATE DATABASE_DEFAULT, principal_id FROM sys.assemblies
                UNION ALL SELECT N'XML schema collection', name COLLATE DATABASE_DEFAULT, principal_id FROM sys.xml_schema_collections
                UNION ALL SELECT N'certificate', name COLLATE DATABASE_DEFAULT, principal_id FROM sys.certificates
                UNION ALL SELECT N'asymmetric key', name COLLATE DATABASE_DEFAULT, principal_id FROM sys.asymmetric_keys
                UNION ALL SELECT N'symmetric key', name COLLATE DATABASE_DEFAULT, principal_id FROM sys.symmetric_keys
                UNION ALL SELECT N'full-text catalog', name COLLATE DATABASE_DEFAULT, principal_id FROM sys.fulltext_catalogs
                UNION ALL SELECT N'service', name COLLATE DATABASE_DEFAULT, principal_id FROM sys.services
                UNION ALL SELECT N'contract', name COLLATE DATABASE_DEFAULT, principal_id FROM sys.service_contracts
                UNION ALL SELECT N'message type', name COLLATE DATABASE_DEFAULT, principal_id FROM sys.service_message_types
                UNION ALL SELECT N'route', name COLLATE DATABASE_DEFAULT, principal_id FROM sys.routes
            ) x
            WHERE x.principal_id IN (SELECT principal_id FROM sys.user_token WHERE principal_id <> 0)
            """),
    ];

    // The system databases grant public a lot by design. Anything given to this user, or to a role it
    // is in (the SQL Agent and Database Mail roles in msdb, for one), is someone's decision and counts.
    private static readonly (string Name, string Sql)[] SystemDatabaseChecks =
    [
        ("role membership", """
            SELECT N'member of database role ' + name COLLATE DATABASE_DEFAULT FROM sys.user_token
            WHERE type = 'ROLE' AND name <> N'public'
            """),
        ("grants to this user", GrantsTo("p.grantee_principal_id <> 0")),
        ("own object permissions", ObjectPermissions("o.is_ms_shipped = 0")),
    ];

    // Run in the gateway's database and every other user database the login can open.
    private static readonly (string Name, string Sql)[] ObjectChecks =
    [
        // What the login is stopped from seeing, the other checks cannot report.
        ("hidden definitions", """
            SELECT N'is denied ' + p.permission_name COLLATE DATABASE_DEFAULT + N', so its rights cannot be checked'
            FROM sys.database_permissions p
            WHERE p.state = 'D' AND p.permission_name IN (N'VIEW DEFINITION', N'VIEW SECURITY DEFINITION')
              AND (p.grantee_principal_id IN (SELECT principal_id FROM sys.user_token)
                   OR p.grantee_principal_id IN (0, DATABASE_PRINCIPAL_ID()))
            """),
        ("database grants", GrantsTo("NOT (p.class = 1 AND p.major_id < 0)")),
        ("schema permissions", """
            SELECT N'has ' + p.permission_name COLLATE DATABASE_DEFAULT + N' on schema ' + s.name COLLATE DATABASE_DEFAULT
            FROM sys.schemas s CROSS JOIN sys.fn_builtin_permissions('SCHEMA') p
            WHERE p.permission_name NOT IN (N'SELECT', N'VIEW DEFINITION')
              AND HAS_PERMS_BY_NAME(QUOTENAME(s.name), 'SCHEMA', p.permission_name) = 1
            """),
        // Objects marked as shipped are included: SSMS's diagram procedures are, and public can run them.
        ("object permissions", ObjectPermissions("1 = 1")),
        // Only objects with a permission on a single column can differ from the object as a whole, which the check
        // above covers, and asking about every column of a large schema takes seconds. Both grants and denies
        // count: a DENY on one column makes the whole object answer no while the other columns still say yes.
        ("column permissions", """
            SELECT N'has UPDATE on column ' + s.name COLLATE DATABASE_DEFAULT + N'.' + o.name COLLATE DATABASE_DEFAULT + N'.' + c.name COLLATE DATABASE_DEFAULT
            FROM sys.objects o
            JOIN sys.columns c ON c.object_id = o.object_id
            JOIN sys.schemas s ON s.schema_id = o.schema_id
            WHERE o.type IN ('U','V')
              -- A login denied a view right cannot see every permission row, so then every column is asked about.
              -- NULL for VIEW SECURITY DEFINITION means a server older than 2022, which has no such right.
              AND (o.object_id IN (SELECT major_id FROM sys.database_permissions WHERE class = 1 AND minor_id > 0)
                   OR ISNULL(HAS_PERMS_BY_NAME(QUOTENAME(DB_NAME()), 'DATABASE', 'VIEW DEFINITION'), 0) <> 1
                   OR ISNULL(HAS_PERMS_BY_NAME(QUOTENAME(DB_NAME()), 'DATABASE', 'VIEW SECURITY DEFINITION'), 1) <> 1)
              AND HAS_PERMS_BY_NAME(QUOTENAME(s.name) + N'.' + QUOTENAME(o.name), 'OBJECT', 'UPDATE', c.name, 'COLUMN') = 1
            """),
        ("user impersonation", """
            SELECT N'has ' + x.p + N' on database principal ' + d.name COLLATE DATABASE_DEFAULT
            FROM sys.database_principals d
            CROSS JOIN (VALUES (N'IMPERSONATE'), (N'ALTER'), (N'CONTROL')) x(p)
            WHERE d.name <> USER_NAME()
              AND HAS_PERMS_BY_NAME(QUOTENAME(d.name),
                    CASE d.type WHEN 'R' THEN 'ROLE' WHEN 'A' THEN 'APPLICATION ROLE' ELSE 'USER' END, x.p) = 1
            """),
    ];

    // Explicit grants of anything beyond reading to this user, its roles, guest or (unless filtered) public.
    private static string GrantsTo(string only) => $"""
        SELECT N'was granted ' + p.permission_name COLLATE DATABASE_DEFAULT + N' on ' + p.class_desc COLLATE DATABASE_DEFAULT
               + ISNULL(N' ' + CASE p.class WHEN 1 THEN OBJECT_SCHEMA_NAME(p.major_id) COLLATE DATABASE_DEFAULT + N'.' + OBJECT_NAME(p.major_id) COLLATE DATABASE_DEFAULT
                                            WHEN 3 THEN SCHEMA_NAME(p.major_id) COLLATE DATABASE_DEFAULT END, N'')
        FROM sys.database_permissions p
        WHERE p.state IN ('G', 'W')
          AND (p.grantee_principal_id IN (SELECT principal_id FROM sys.user_token)
               OR p.grantee_principal_id IN (0, DATABASE_PRINCIPAL_ID()))
          AND p.permission_name NOT IN (N'CONNECT', N'SELECT', N'VIEW DEFINITION',
                N'VIEW SECURITY DEFINITION', N'VIEW PERFORMANCE DEFINITION',
                N'VIEW ANY COLUMN ENCRYPTION KEY DEFINITION', N'VIEW ANY COLUMN MASTER KEY DEFINITION')
          AND {only}
        """;

    private static string ObjectPermissions(string only) => $"""
        SELECT N'has ' + p.permission_name COLLATE DATABASE_DEFAULT + N' on ' + s.name COLLATE DATABASE_DEFAULT + N'.' + o.name COLLATE DATABASE_DEFAULT
        FROM sys.objects o
        JOIN sys.schemas s ON s.schema_id = o.schema_id
        CROSS JOIN sys.fn_builtin_permissions('OBJECT') p
        WHERE {only} AND o.type IN ('U','V','SN','P','PC','X','FN','IF','TF','FS','FT','AF','SO','SQ')
          AND p.permission_name NOT IN (N'SELECT', N'VIEW DEFINITION', N'VIEW CHANGE TRACKING')
          AND HAS_PERMS_BY_NAME(QUOTENAME(s.name) + N'.' + QUOTENAME(o.name), 'OBJECT', p.permission_name) = 1
          -- The server reports INSERT on temporal history tables to any reader, yet refuses every direct insert.
          -- A real grant is still caught by the grant and schema checks.
          AND NOT (p.permission_name = N'INSERT'
                   AND EXISTS (SELECT 1 FROM sys.tables t WHERE t.object_id = o.object_id AND t.temporal_type = 1))
        """;

    // These do not let the login write by themselves, but the approver should know. The gate blocks their use.
    private const string Notes = """
        SELECT N'server option "' + name COLLATE DATABASE_DEFAULT + N'" is on' FROM sys.configurations
        WHERE name IN (N'Ad Hoc Distributed Queries', N'cross db ownership chaining') AND CAST(value_in_use AS int) = 1
        UNION ALL
        SELECT N'linked server is defined: ' + name COLLATE DATABASE_DEFAULT FROM sys.servers WHERE is_linked = 1
        """;

    // Not about writing either: whether SQL Server itself still refuses what the config denies, and only that.
    private static string DenyDifferences(Policy policy) => $"""
        SET NOCOUNT ON;
        {LeastPrivilegeScript.Wanted([.. policy.DenyTables.Select(t => (t, (string?)null)),
            .. policy.DenyColumns.Select(c => (c.Table, (string?)c.Column))])}
        {LeastPrivilegeScript.Walk}
        SELECT N'DENY missing: the login can still read ' + OBJECT_SCHEMA_NAME(d.id) COLLATE DATABASE_DEFAULT + N'.'
               + o.name COLLATE DATABASE_DEFAULT + ISNULL(N'.' + COL_NAME(d.id, NULLIF(d.col, 0)) COLLATE DATABASE_DEFAULT, N'')
               + N' (run the login script again)'
        FROM @deny d JOIN sys.objects o ON o.object_id = d.id
        CROSS APPLY (SELECT QUOTENAME(OBJECT_SCHEMA_NAME(d.id)) + N'.' + QUOTENAME(o.name) AS name) n
        WHERE o.type IN ('U', 'V', 'SN', 'IF', 'TF')
          AND (HAS_PERMS_BY_NAME(n.name, 'OBJECT', 'SELECT') = 1
               OR EXISTS (SELECT 1 FROM sys.columns c WHERE c.object_id = d.id AND (d.col = 0 OR c.column_id = d.col)
                          AND HAS_PERMS_BY_NAME(n.name, 'OBJECT', 'SELECT', c.name, 'COLUMN') = 1))
        UNION ALL
        SELECT N'DENY not in the config: ' + OBJECT_SCHEMA_NAME(p.major_id) COLLATE DATABASE_DEFAULT + N'.'
               + OBJECT_NAME(p.major_id) COLLATE DATABASE_DEFAULT
               + ISNULL(N'.' + COL_NAME(p.major_id, NULLIF(p.minor_id, 0)) COLLATE DATABASE_DEFAULT, N'')
               + N' is denied to this user (REVOKE SELECT if it should be readable)'
        FROM sys.database_permissions p
        WHERE p.class = 1 AND p.state = 'D' AND p.permission_name = N'SELECT'
          AND p.grantee_principal_id = DATABASE_PRINCIPAL_ID()
          AND NOT EXISTS (SELECT 1 FROM @deny d WHERE d.id = p.major_id AND d.col IN (0, p.minor_id))
        """;

    public async Task<PreflightReport> CheckAsync(CancellationToken ct)
    {
        var findings = new List<string>();
        var notes = new List<string>();
        var identity = "identity unknown";
        var checkedDatabases = new List<string>();

        async Task Run(SqlConnection connection, string check, string sql, List<string> into, string prefix)
        {
            try
            {
                var rows = await connection.ReadAsync(sql, r => r.IsDBNull(0) ? "unnamed permission" : r.GetString(0), ct);
                into.AddRange(rows.Select(r => prefix + r));
            }
            catch (Exception e) when (e is SqlException or InvalidOperationException)
            {
                into.Add($"{prefix}could not check {check}{Number(e)}");
            }
        }

        try
        {
            await using var connection = Connections.Create(connectionString);
            await connection.OpenAsync(ct);

            identity = (await connection.ReadAsync(
                "SELECT N'login ' + SUSER_SNAME() + N', user ' + USER_NAME() + N', database ' + DB_NAME() "
                + "+ N', SQL Server ' + CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(40))",
                r => r.GetString(0), ct))[0];

            foreach (var (name, sql) in ServerChecks) await Run(connection, name, sql, findings, "");
            foreach (var (name, sql) in SessionChecks.Concat(RoleAndDatabaseChecks).Concat(ObjectChecks))
                await Run(connection, name, sql, findings, "");

            var others = await connection.ReadAsync("""
                SELECT name, CAST(CASE WHEN name IN (N'master', N'model', N'msdb') THEN 1 ELSE 0 END AS bit)
                FROM sys.databases
                WHERE database_id <> DB_ID() AND name <> N'tempdb' AND state = 0 AND HAS_DBACCESS(name) = 1
                """, r => (Name: r.GetString(0), System: r.GetBoolean(1)), ct);

            foreach (var (database, system) in others)
            {
                checkedDatabases.Add(database);
                var run = $"EXEC [{database.Replace("]", "]]")}].sys.sp_executesql N'";
                foreach (var (name, sql) in RoleAndDatabaseChecks.Concat(system ? SystemDatabaseChecks : ObjectChecks))
                    await Run(connection, name, run + sql.Replace("'", "''") + "'", findings, $"[{database}] ");
            }

            await Run(connection, "server options", Notes, notes, "");
            if (policy is not null)
                await Run(connection, "the database's DENYs against the config", DenyDifferences(policy), notes, "");
        }
        catch (Exception e) when (e is SqlException or InvalidOperationException or ArgumentException or FormatException)
        {
            // The message may name the server or repeat part of the connection string.
            findings.Add($"could not connect or run the checks{Number(e)}");
            if (SqlServerQueryRunner.CertificateHint(e) is { } hint) findings.Add(hint);
        }

        var safe = findings.Count == 0;
        var text = new StringBuilder()
            .AppendLine("Docent permission check")
            .AppendLine(identity)
            .AppendLine()
            .AppendLine(safe
                ? "SAFE: no permission to write, execute, alter, unmask or impersonate was found."
                : $"UNSAFE: {findings.Count} problem(s). Docent will not serve with this login.");
        foreach (var finding in findings) text.Append("  - ").AppendLine(finding);
        if (checkedDatabases.Count > 0)
            text.AppendLine().AppendLine("Also checked: " + string.Join(", ", checkedDatabases));
        if (notes.Count > 0)
        {
            text.AppendLine().AppendLine("Notes (not blocking):");
            foreach (var note in notes) text.Append("  - ").AppendLine(note);
        }
        text.AppendLine().AppendLine("Not covered: tempdb (every login can create temporary tables there), "
            + "what public is granted on Microsoft's own objects in master, model and msdb, and permissions changed after this check.");

        return new PreflightReport(safe, findings, text.ToString());
    }

    private static string Number(Exception e) => e is SqlException sql ? $" (SQL Server error {sql.Number})" : "";
}
