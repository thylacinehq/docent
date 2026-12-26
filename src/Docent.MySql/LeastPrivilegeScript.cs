using System.Text;
using Docent.Core;

namespace Docent.MySql;

/// <summary>The script <c>docent init</c> prints: a user that can read the chosen databases and nothing else.</summary>
public static class LeastPrivilegeScript
{
    /// <param name="database">Where the temporary procedure is made, and the default for <paramref name="schemas"/>.</param>
    /// <param name="login">The user name.</param>
    /// <param name="schemas">The databases to read.</param>
    /// <param name="denyTables">Names and no data.</param>
    /// <param name="denyColumns">Names and no data.</param>
    /// <param name="host">Where the user may connect from.</param>
    public static string For(string database = "YourDatabase", string login = "docent_reader",
        IReadOnlyList<string>? schemas = null, IReadOnlyList<TableName>? denyTables = null,
        IReadOnlyList<ColumnName>? denyColumns = null, string host = "%")
    {
        var databases = schemas is { Count: > 0 } ? schemas : [database];
        if (databases.Append(database).Any(d => Connections.SystemDatabases.Contains(d, StringComparer.OrdinalIgnoreCase)))
            throw new ArgumentException("A system database cannot be granted to the Docent user.");

        var user = Text(login) + "@" + Text(host);
        var wanted = new StringBuilder();
        foreach (var t in denyTables ?? [])
            wanted.AppendLine($"    INSERT IGNORE INTO docent_deny VALUES ({Text(t.Schema)}, {Text(t.Name)}, '');");
        foreach (var c in denyColumns ?? [])
            wanted.AppendLine($"    INSERT IGNORE INTO docent_deny VALUES ({Text(c.Table.Schema)}, {Text(c.Table.Name)}, {Text(c.Column)});");
        var schemaRows = string.Join("\n", databases.Select(d => $"    INSERT IGNORE INTO docent_db VALUES ({Text(d)});"));

        return Template
            .Replace("{USER_TEXT}", Text(user))
            .Replace("{USER}", user)
            .Replace("{DATABASE}", Connections.Quote(database))
            .Replace("{SCHEMAS}", schemaRows)
            .Replace("{DENIED}", wanted.ToString().TrimEnd());
    }

    // Set sql_mode first: below, a backslash inside a literal escapes.
    private static string Text(string value) => "'" + value.Replace("\\", "\\\\").Replace("'", "''") + "'";

    private const string Template = """
        -- Docent read-only user for MySQL 8. Read it, set the password, then run it as an administrator
        -- with the mysql client (it uses DELIMITER). Afterwards run `docent check`.
        -- It can be run again, for instance after the deny lists, tables or views change: it first takes
        -- back everything this user was granted, so use this user for Docent only.
        -- It grants SELECT per table and per column. Denied tables and columns get REFERENCES instead,
        -- which shows their names and none of their data. A new table is unreadable until this is run again.
        -- A view with SQL SECURITY DEFINER (MySQL's default) reads with its owner's rights, so it is only
        -- granted if nothing under it is denied or outside these databases. To read such a view anyway,
        -- ALTER it to SQL SECURITY INVOKER; MySQL then checks this user's own column grants.
        -- It drops the histograms of denied columns, because they hold real values anyone can read.
        SET SESSION sql_mode = 'ONLY_FULL_GROUP_BY,STRICT_TRANS_TABLES,NO_ENGINE_SUBSTITUTION';

        -- Replace CHANGE_ME with a strong password in single quotes. As written it is a syntax error on purpose.
        CREATE USER IF NOT EXISTS {USER} IDENTIFIED BY CHANGE_ME;
        REVOKE ALL PRIVILEGES, GRANT OPTION FROM {USER};

        USE {DATABASE};
        DROP PROCEDURE IF EXISTS docent_grant;
        DELIMITER //
        CREATE PROCEDURE docent_grant() SQL SECURITY INVOKER
        BEGIN
            DECLARE done INT DEFAULT 0;
            DECLARE v_db, v_name VARCHAR(64) CHARACTER SET utf8mb3;
            DECLARE v_type VARCHAR(16);
            DECLARE v_problem VARCHAR(512) CHARACTER SET utf8mb3;
            DECLARE objects CURSOR FOR SELECT db, name, type FROM docent_object;
            DECLARE histograms CURSOR FOR
                SELECT s.SCHEMA_NAME, s.TABLE_NAME, s.COLUMN_NAME FROM information_schema.COLUMN_STATISTICS s
                JOIN docent_deny d ON d.db = s.SCHEMA_NAME COLLATE utf8mb3_general_ci
                    AND d.name = s.TABLE_NAME COLLATE utf8mb3_general_ci
                    AND (d.col = '' OR d.col = s.COLUMN_NAME COLLATE utf8mb3_general_ci);
            DECLARE CONTINUE HANDLER FOR NOT FOUND SET done = 1;

            SET SESSION group_concat_max_len = 16777216;
            DROP TEMPORARY TABLE IF EXISTS docent_db, docent_db_again, docent_deny, docent_more, docent_object, docent_dirty, docent_bad;
            CREATE TEMPORARY TABLE docent_db (db VARCHAR(64) CHARACTER SET utf8mb3 COLLATE utf8mb3_general_ci PRIMARY KEY);
            CREATE TEMPORARY TABLE docent_deny (
                db VARCHAR(64) CHARACTER SET utf8mb3 COLLATE utf8mb3_general_ci,
                name VARCHAR(64) CHARACTER SET utf8mb3 COLLATE utf8mb3_general_ci,
                col VARCHAR(64) CHARACTER SET utf8mb3 COLLATE utf8mb3_general_ci,  -- '' means all of it
                PRIMARY KEY (db, name, col));
        {SCHEMAS}
        {DENIED}
            -- MySQL cannot read one temporary table twice in a statement.
            CREATE TEMPORARY TABLE docent_db_again AS SELECT db FROM docent_db;

            -- A grant to the anonymous account applies to every user and cannot be taken back from one.
            IF EXISTS (SELECT 1 FROM mysql.db WHERE User = '')
                OR EXISTS (SELECT 1 FROM mysql.tables_priv WHERE User = '')
                OR EXISTS (SELECT 1 FROM mysql.procs_priv WHERE User = '') THEN
                SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'Docent: the anonymous account has grants. Revoke them; nothing was granted.';
            END IF;

            -- A misspelt name would protect nothing.
            SET v_problem = (SELECT CONCAT(d.db, '.', d.name, IF(d.col = '', '', CONCAT('.', d.col))) FROM docent_deny d
                WHERE NOT EXISTS (SELECT 1 FROM information_schema.COLUMNS c
                    WHERE c.TABLE_SCHEMA COLLATE utf8mb3_general_ci = d.db AND c.TABLE_NAME COLLATE utf8mb3_general_ci = d.name
                      AND (d.col = '' OR c.COLUMN_NAME COLLATE utf8mb3_general_ci = d.col))
                LIMIT 1);
            IF v_problem IS NOT NULL THEN
                SET v_problem = LEFT(CONCAT('Docent: not found, so nothing was granted: ', v_problem), 128);
                SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = v_problem;
            END IF;

            -- A generated column that reads a denied one holds the same data.
            CREATE TEMPORARY TABLE docent_more LIKE docent_deny;
            REPEAT
                DELETE FROM docent_more;
                INSERT IGNORE INTO docent_more
                    SELECT d.db, d.name, c.COLUMN_NAME FROM docent_deny d
                    JOIN information_schema.COLUMNS c ON c.TABLE_SCHEMA COLLATE utf8mb3_general_ci = d.db
                        AND c.TABLE_NAME COLLATE utf8mb3_general_ci = d.name
                    WHERE d.col <> '' AND LOCATE(LOWER(CONCAT('`', REPLACE(d.col, '`', '``'), '`')),
                        LOWER(CONVERT(c.GENERATION_EXPRESSION USING utf8mb3))) > 0;
                INSERT IGNORE INTO docent_deny SELECT * FROM docent_more;
            UNTIL ROW_COUNT() = 0 END REPEAT;

            CREATE TEMPORARY TABLE docent_object AS
                SELECT t.TABLE_SCHEMA AS db, t.TABLE_NAME AS name,
                       CASE WHEN t.ENGINE IN ('FEDERATED', 'MRG_MYISAM') THEN 'refused'
                            WHEN t.TABLE_TYPE <> 'VIEW' THEN 'table'
                            WHEN v.SECURITY_TYPE = 'INVOKER' THEN 'invoker' ELSE 'definer' END AS type
                FROM information_schema.TABLES t
                JOIN docent_db s ON s.db = t.TABLE_SCHEMA COLLATE utf8mb3_general_ci
                LEFT JOIN information_schema.VIEWS v ON v.TABLE_SCHEMA = t.TABLE_SCHEMA AND v.TABLE_NAME = t.TABLE_NAME;

            -- "Dirty": reading it with someone else's rights could show something denied. First the objects
            -- that are dirty by themselves, then every view over one.
            CREATE TEMPORARY TABLE docent_dirty (
                db VARCHAR(64) CHARACTER SET utf8mb3 COLLATE utf8mb3_general_ci,
                name VARCHAR(64) CHARACTER SET utf8mb3 COLLATE utf8mb3_general_ci,
                PRIMARY KEY (db, name));
            INSERT IGNORE INTO docent_dirty SELECT db, name FROM docent_deny;
            INSERT IGNORE INTO docent_dirty SELECT db, name FROM docent_object WHERE type = 'refused';
            INSERT IGNORE INTO docent_dirty
                SELECT VIEW_SCHEMA, VIEW_NAME FROM information_schema.VIEW_TABLE_USAGE u
                JOIN docent_db s ON s.db = u.VIEW_SCHEMA COLLATE utf8mb3_general_ci
                WHERE u.TABLE_SCHEMA COLLATE utf8mb3_general_ci NOT IN (SELECT db FROM docent_db_again);
            INSERT IGNORE INTO docent_dirty
                SELECT TABLE_SCHEMA, TABLE_NAME FROM information_schema.VIEW_ROUTINE_USAGE r
                JOIN docent_db s ON s.db = r.TABLE_SCHEMA COLLATE utf8mb3_general_ci;
            INSERT IGNORE INTO docent_dirty
                SELECT v.TABLE_SCHEMA, v.TABLE_NAME FROM information_schema.VIEWS v
                JOIN docent_db s ON s.db = v.TABLE_SCHEMA COLLATE utf8mb3_general_ci
                WHERE LOWER(v.VIEW_DEFINITION) REGEXP '`(mysql|information_schema|performance_schema|sys)`[.]';
            CREATE TEMPORARY TABLE docent_bad LIKE docent_dirty;
            REPEAT
                DELETE FROM docent_bad;
                INSERT IGNORE INTO docent_bad
                    SELECT u.VIEW_SCHEMA, u.VIEW_NAME FROM information_schema.VIEW_TABLE_USAGE u
                    JOIN docent_dirty d ON d.db = u.TABLE_SCHEMA COLLATE utf8mb3_general_ci
                        AND d.name = u.TABLE_NAME COLLATE utf8mb3_general_ci;
                INSERT IGNORE INTO docent_dirty SELECT * FROM docent_bad;
            UNTIL ROW_COUNT() = 0 END REPEAT;

            SET done = 0;
            OPEN histograms;
            histogram: LOOP
                FETCH histograms INTO v_db, v_name, v_problem;
                IF done THEN LEAVE histogram; END IF;
                SET @docent = CONCAT('ANALYZE TABLE `', REPLACE(v_db, '`', '``'), '`.`', REPLACE(v_name, '`', '``'),
                    '` DROP HISTOGRAM ON `', REPLACE(v_problem, '`', '``'), '`');
                PREPARE docent FROM @docent;
                EXECUTE docent;
                DEALLOCATE PREPARE docent;
            END LOOP;
            CLOSE histograms;

            SET done = 0;
            OPEN objects;
            object: LOOP
                FETCH objects INTO v_db, v_name, v_type;
                IF done THEN LEAVE object; END IF;
                BEGIN
                    DECLARE v_open, v_closed MEDIUMTEXT CHARACTER SET utf8mb3;
                    DECLARE v_all, v_dirty INT;
                    DECLARE v_privileges MEDIUMTEXT CHARACTER SET utf8mb3;

                    SELECT COUNT(*) INTO v_all FROM docent_deny WHERE db = v_db AND name = v_name AND col = '';
                    SELECT COUNT(*) INTO v_dirty FROM docent_dirty WHERE db = v_db AND name = v_name;
                    SELECT GROUP_CONCAT(IF(d.col IS NULL, CONCAT('`', REPLACE(c.COLUMN_NAME, '`', '``'), '`'), NULL)
                                        ORDER BY c.ORDINAL_POSITION),
                           GROUP_CONCAT(IF(d.col IS NULL, NULL, CONCAT('`', REPLACE(c.COLUMN_NAME, '`', '``'), '`'))
                                        ORDER BY c.ORDINAL_POSITION)
                      INTO v_open, v_closed
                      FROM information_schema.COLUMNS c
                      LEFT JOIN docent_deny d ON d.db = v_db AND d.name = v_name
                          AND d.col = c.COLUMN_NAME COLLATE utf8mb3_general_ci
                     WHERE c.TABLE_SCHEMA = v_db AND c.TABLE_NAME = v_name;

                    SET v_privileges = CASE
                        WHEN v_all > 0 OR v_type = 'refused' OR (v_type = 'definer' AND v_dirty > 0) THEN 'REFERENCES'
                        WHEN v_closed IS NULL THEN 'SELECT'
                        WHEN v_open IS NULL THEN CONCAT('REFERENCES (', v_closed, ')')
                        ELSE CONCAT('SELECT (', v_open, '), REFERENCES (', v_closed, ')') END;
                    IF v_type IN ('invoker', 'definer') AND v_privileges LIKE 'SELECT%' THEN
                        SET v_privileges = CONCAT(v_privileges, ', SHOW VIEW');
                    END IF;

                    SET @docent = CONCAT('GRANT ', v_privileges, ' ON `', REPLACE(v_db, '`', '``'), '`.`',
                        REPLACE(v_name, '`', '``'), '` TO ', {USER_TEXT});
                    PREPARE docent FROM @docent;
                    EXECUTE docent;
                    DEALLOCATE PREPARE docent;
                END;
                -- A SELECT that finds nothing inside the loop must not end it.
                SET done = 0;
            END LOOP;
            CLOSE objects;

            DROP TEMPORARY TABLE docent_db, docent_db_again, docent_deny, docent_more, docent_object, docent_dirty, docent_bad;
        END//
        DELIMITER ;
        CALL docent_grant();
        DROP PROCEDURE docent_grant;

        """;
}
