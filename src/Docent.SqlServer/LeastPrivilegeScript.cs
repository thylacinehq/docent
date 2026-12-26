using System.Text;
using Docent.Core;

namespace Docent.SqlServer;

/// <summary>The script <c>docent init</c> prints: a login that can read the chosen schemas and nothing else.</summary>
public static class LeastPrivilegeScript
{
    public static string For(string database = "YourDatabase", string login = "docent_reader",
        IReadOnlyList<string>? schemas = null, IReadOnlyList<TableName>? denyTables = null,
        IReadOnlyList<ColumnName>? denyColumns = null)
    {
        var db = Name(database);
        var user = Name(login);
        var script = new StringBuilder($"""
            -- Docent read-only login. Read it, set the password, then run it as an administrator.
            -- Afterwards run `docent check` to prove the login cannot write.
            -- It can be run again, for instance after the deny lists or the views change.
            USE [master];
            GO
            -- Replace CHANGE_ME. As written it fails the password policy on purpose.
            IF SUSER_ID({Text(login)}) IS NULL
                CREATE LOGIN {user} WITH PASSWORD = N'CHANGE_ME', CHECK_POLICY = ON;
            GO
            USE {db};
            GO
            -- Docent requires dbo as the default schema, so a name without a schema means the same to both.
            IF DATABASE_PRINCIPAL_ID({Text(login)}) IS NULL
                CREATE USER {user} FOR LOGIN {user} WITH DEFAULT_SCHEMA = [dbo];
            GO

            """);
        var denied = (denyTables ?? []).Select(t => (Table: t, Column: (string?)null))
            .Concat((denyColumns ?? []).Select(c => (c.Table, Column: (string?)c.Column))).ToList();
        if (denied.Count > 0) script.Append(Deny(user, denied));
        script.AppendLine("-- Data: SELECT on these schemas only. No roles, no EXECUTE.");
        foreach (var schema in schemas is { Count: > 0 } ? schemas : ["dbo"])
            script.AppendLine($"GRANT SELECT ON SCHEMA::{Name(schema)} TO {user};");
        script.Append($"""
            -- Metadata: lets Docent read view definitions and see which tables each view and synonym reads.
            GRANT VIEW DEFINITION TO {user};
            GRANT SELECT ON sys.sql_expression_dependencies TO {user};
            GO

            """);
        return script.ToString();
    }

    /// <summary>
    /// Fills @deny (object id, column id or 0 for all) from @wanted (quoted name, column or null), following
    /// views, functions, computed columns, synonyms and history tables. Needs no administrator rights.
    /// </summary>
    internal const string Walk = """
            -- col 0 means the whole object. A synonym has no columns, so it is always denied as a whole.
            DECLARE @deny TABLE (id int, col int, PRIMARY KEY (id, col));
            INSERT @deny SELECT DISTINCT OBJECT_ID(name), ISNULL(COLUMNPROPERTY(OBJECT_ID(name), col, 'ColumnId'), 0) FROM @wanted;

            -- What each view and function reads, by object, then by column (col -1: the columns are unknown).
            DECLARE @uses TABLE (id int, part int, ref int, col int);
            INSERT @uses
            SELECT referencing_id, referencing_minor_id,
                   ISNULL(referenced_id, OBJECT_ID(QUOTENAME(ISNULL(referenced_schema_name, N'dbo')) + N'.' + QUOTENAME(referenced_entity_name))),
                   referenced_minor_id
            FROM sys.sql_expression_dependencies
            WHERE referencing_class = 1 AND referenced_class = 1 AND referenced_server_name IS NULL
              AND ISNULL(referenced_database_name, DB_NAME()) = DB_NAME();

            DECLARE @id int, @module nvarchar(600);
            DECLARE modules CURSOR LOCAL FAST_FORWARD FOR
                SELECT object_id, QUOTENAME(SCHEMA_NAME(schema_id)) + N'.' + QUOTENAME(name)
                FROM sys.objects WHERE is_ms_shipped = 0 AND type IN ('V', 'IF', 'TF', 'FN');
            OPEN modules;
            FETCH NEXT FROM modules INTO @id, @module;
            WHILE @@FETCH_STATUS = 0
            BEGIN
                BEGIN TRY
                    -- A view over something since dropped reports no columns, and says so.
                    INSERT @uses SELECT @id, 0, referenced_id, CASE WHEN is_all_columns_found = 1 THEN referenced_minor_id ELSE -1 END
                    FROM sys.dm_sql_referenced_entities(@module, 'OBJECT')
                    WHERE referenced_id IS NOT NULL AND (referenced_minor_id > 0 OR is_all_columns_found = 0);
                END TRY
                BEGIN CATCH
                    -- The columns cannot be listed at all. Count it as reading every column of what it names.
                    INSERT @uses SELECT @id, 0, ref, -1 FROM @uses WHERE id = @id AND part = 0;
                END CATCH;
                FETCH NEXT FROM modules INTO @id, @module;
            END;
            CLOSE modules;
            DEALLOCATE modules;

            -- Follows the chain until nothing more is found.
            DECLARE @added int = 1;
            WHILE @added > 0
            BEGIN
                -- Views, functions and computed columns that read something denied.
                INSERT @deny
                SELECT DISTINCT u.id, u.part FROM @uses u
                JOIN sys.objects o ON o.object_id = u.id
                JOIN @deny d ON d.id = u.ref AND (d.col = 0 OR d.col = u.col OR u.col = -1)
                WHERE (o.type IN ('V', 'IF', 'TF', 'FN') OR u.part > 0)
                  AND NOT EXISTS (SELECT 1 FROM @deny x WHERE x.id = u.id AND x.col = u.part);
                SET @added = @@ROWCOUNT;

                -- Synonyms for anything with a denial.
                INSERT @deny
                SELECT s.object_id, 0 FROM sys.synonyms s
                -- Not asked about another database: that fails for a login with no access to it.
                WHERE EXISTS (SELECT 1 FROM @deny d WHERE d.id = CASE
                        WHEN PARSENAME(s.base_object_name, 4) IS NULL
                         AND ISNULL(PARSENAME(s.base_object_name, 3), DB_NAME()) = DB_NAME()
                        THEN OBJECT_ID(s.base_object_name) END)
                  AND NOT EXISTS (SELECT 1 FROM @deny x WHERE x.id = s.object_id);
                SET @added += @@ROWCOUNT;

                -- History tables of temporal tables.
                INSERT @deny
                SELECT DISTINCT t.history_table_id, h.col FROM @deny d
                JOIN sys.tables t ON t.object_id = d.id AND t.history_table_id IS NOT NULL
                CROSS APPLY (SELECT CASE WHEN d.col = 0 THEN 0
                    ELSE COLUMNPROPERTY(t.history_table_id, COL_NAME(d.id, d.col), 'ColumnId') END AS col) h
                WHERE NOT EXISTS (SELECT 1 FROM @deny x WHERE x.id = t.history_table_id AND x.col = h.col);
                SET @added += @@ROWCOUNT;
            END;
            """;

    // No GO between this and the grants: with XACT_ABORT, a failure here means nothing is granted.
    private static string Deny(string user, IReadOnlyList<(TableName Table, string? Column)> denied)
    {
        var rows = Wanted(denied);

        return $"""
            -- Denied by the Docent policy. SQL Server skips a DENY on a table when a view, synonym, inline
            -- function or computed column of the same owner reads it, so those are found and denied too.
            -- Removing a name from the policy does not remove its DENY: use REVOKE SELECT for that.
            SET NOCOUNT ON;
            SET XACT_ABORT ON;
            {rows}
            DECLARE @missing nvarchar(2000) = (SELECT TOP 1 name + ISNULL(N'.' + col, N'') FROM @wanted
                WHERE OBJECT_ID(name) IS NULL OR (col IS NOT NULL AND OBJECTPROPERTY(OBJECT_ID(name), 'IsTable') | OBJECTPROPERTY(OBJECT_ID(name), 'IsView') = 1
                    AND COLUMNPROPERTY(OBJECT_ID(name), col, 'ColumnId') IS NULL));
            IF @missing IS NOT NULL
            BEGIN
                SET @missing = N'Docent: not found, so nothing was granted: ' + @missing;
                THROW 50000, @missing, 1;
            END;

            {Walk}
            DECLARE @sql nvarchar(max) = N'';
            SELECT @sql += N'DENY SELECT ON OBJECT::' + QUOTENAME(OBJECT_SCHEMA_NAME(d.id)) + N'.' + QUOTENAME(o.name)
                + CASE WHEN d.col > 0 THEN N' (' + QUOTENAME(COL_NAME(d.id, d.col)) + N')' ELSE N'' END
                + {Text($" TO {user};")}
            FROM @deny d JOIN sys.objects o ON o.object_id = d.id
            WHERE o.type IN ('U', 'V', 'SN', 'IF', 'TF');
            EXEC (@sql);

            -- For the administrator: everything that was just denied.
            SELECT OBJECT_SCHEMA_NAME(d.id) AS [schema], OBJECT_NAME(d.id) AS [denied], COL_NAME(d.id, NULLIF(d.col, 0)) AS [column]
            FROM @deny d ORDER BY 1, 2, 3;


            """;
    }

    internal static string Wanted(IReadOnlyList<(TableName Table, string? Column)> denied)
    {
        var rows = new StringBuilder("DECLARE @wanted TABLE (name nvarchar(600), col sysname NULL);\n");
        foreach (var (table, column) in denied)
            rows.AppendLine($"INSERT @wanted VALUES ({Text(Name(table.Schema) + "." + Name(table.Name))}, "
                + $"{(column is null ? "NULL" : Text(column))});");
        return rows.ToString();
    }

    private static string Name(string identifier) => "[" + identifier.Replace("]", "]]") + "]";

    private static string Text(string value) => "N'" + value.Replace("'", "''") + "'";
}
