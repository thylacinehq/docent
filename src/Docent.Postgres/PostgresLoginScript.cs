using System.Text;
using Docent.Core;

namespace Docent.Postgres;

/// <summary>The script <c>docent init</c> prints: a login that can read the chosen schemas and nothing else.</summary>
public static class PostgresLoginScript
{
    public static string For(string database = "yourdatabase", string login = "docent_reader",
        IReadOnlyList<string>? schemas = null, IReadOnlyList<TableName>? denyTables = null,
        IReadOnlyList<ColumnName>? denyColumns = null)
    {
        var db = Sql.Name(database);
        var user = Sql.Name(login);
        var chosen = schemas is { Count: > 0 } ? schemas : ["public"];
        var denied = Denials.Of(denyTables, denyColumns);
        var schemaList = "ARRAY[" + string.Join(", ", chosen.Select(Sql.Text)) + "]::text[]";

        return new StringBuilder($"""
            -- Docent read-only login for PostgreSQL. Read it, set the password, then run it as a superuser
            -- while connected to the database Docent will read. Afterwards run `docent check`.
            -- It can be run again, for instance after the deny lists, the tables or the views change.
            -- Tables and views created later are NOT readable until it is run again.
            --
            -- It changes two things for every role, not only Docent's:
            --   * PUBLIC loses TEMPORARY on this database;
            --   * PUBLIC loses EXECUTE on the large object functions that write.
            -- GRANT them back to the roles that need them.
            --
            -- All or nothing: any error rolls the whole script back.
            BEGIN;
            SET LOCAL standard_conforming_strings = on;

            -- Replace CHANGE_ME. The script refuses to create the login while it is unchanged. The password is
            -- only used when the login is created. Your server may log this statement; rotate it if so.
            DO $docent$
            DECLARE password text := 'CHANGE_ME';
            BEGIN
                IF pg_catalog.current_database() <> {Sql.Text(database)} THEN
                    RAISE EXCEPTION 'Docent: connect to the database named in this script first';
                END IF;
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = {Sql.Text(login)}) THEN
                    IF password = 'CHANGE' || '_ME' THEN
                        RAISE EXCEPTION 'Docent: replace CHANGE_ME with a strong password';
                    END IF;
                    EXECUTE pg_catalog.format('CREATE ROLE %I LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT '
                        'NOREPLICATION NOBYPASSRLS PASSWORD %L', {Sql.Text(login)}, password);
                END IF;
            END
            $docent$;

            -- Defaults only; the login can change them for its own session. The rights below are the real limit.
            ALTER ROLE {user} IN DATABASE {db} SET default_transaction_read_only = on;
            ALTER ROLE {user} IN DATABASE {db} SET search_path = '';
            ALTER ROLE {user} IN DATABASE {db} SET statement_timeout = '60s';

            REVOKE TEMPORARY ON DATABASE {db} FROM PUBLIC;
            REVOKE CREATE, TEMPORARY ON DATABASE {db} FROM {user};
            GRANT CONNECT ON DATABASE {db} TO {user};

            DO $docent$
            DECLARE f pg_catalog.regprocedure;
            BEGIN
                FOR f IN SELECT p.oid FROM pg_catalog.pg_proc p
                         WHERE p.pronamespace = 'pg_catalog'::pg_catalog.regnamespace AND p.proname IN
                           ('lo_creat', 'lo_create', 'lo_from_bytea', 'lo_put', 'lowrite', 'lo_truncate',
                            'lo_truncate64', 'lo_unlink')
                LOOP
                    EXECUTE pg_catalog.format('REVOKE EXECUTE ON FUNCTION %s FROM PUBLIC', f);
                END LOOP;
            END
            $docent$;

            -- What the policy denies, followed through views, generated columns, partitions and child tables.
            CREATE TEMPORARY TABLE docent_denied ON COMMIT DROP AS
            {Denials.Closure(denied)};

            DO $docent$
            DECLARE
                wanted_schema text;
                missing text;
                r record;
                columns text;
            BEGIN
                SELECT x INTO missing FROM pg_catalog.unnest({schemaList}) x
                WHERE NOT EXISTS (SELECT 1 FROM pg_catalog.pg_namespace n WHERE n.nspname = x) LIMIT 1;
                IF missing IS NOT NULL THEN
                    RAISE EXCEPTION 'Docent: schema not found, so nothing was granted: %', missing;
                END IF;

                SELECT pg_catalog.concat_ws('.', w.s, w.t, w.c) INTO missing FROM ({Denials.Wanted(denied)}) w(s, t, c)
                WHERE NOT EXISTS (
                    SELECT 1 FROM pg_catalog.pg_class k
                    JOIN pg_catalog.pg_namespace n ON n.oid = k.relnamespace
                    WHERE pg_catalog.lower(n.nspname) = pg_catalog.lower(w.s)
                      AND pg_catalog.lower(k.relname) = pg_catalog.lower(w.t) AND k.relkind IN ('r', 'p', 'v', 'm', 'f')
                      AND (w.c IS NULL OR EXISTS (SELECT 1 FROM pg_catalog.pg_attribute a WHERE a.attrelid = k.oid
                           AND a.attnum > 0 AND NOT a.attisdropped AND pg_catalog.lower(a.attname) = pg_catalog.lower(w.c))))
                LIMIT 1;
                IF missing IS NOT NULL THEN
                    RAISE EXCEPTION 'Docent: not found, so nothing was granted: %', missing;
                END IF;

                -- Start from nothing, so a second run matches the policy as it is now.
                FOR wanted_schema IN SELECT nspname FROM pg_catalog.pg_namespace
                    WHERE nspname !~ '^pg_' AND nspname <> 'information_schema'
                LOOP
                    EXECUTE pg_catalog.format('REVOKE ALL ON ALL TABLES IN SCHEMA %I FROM %I', wanted_schema, {Sql.Text(login)});
                    EXECUTE pg_catalog.format('REVOKE ALL ON SCHEMA %I FROM %I', wanted_schema, {Sql.Text(login)});
                END LOOP;

                -- Data: SELECT on tables and views of these schemas only. No roles, no sequences.
                FOREACH wanted_schema IN ARRAY {schemaList} LOOP
                    EXECUTE pg_catalog.format('GRANT USAGE ON SCHEMA %I TO %I', wanted_schema, {Sql.Text(login)});
                    FOR r IN
                        SELECT k.oid, k.relname FROM pg_catalog.pg_class k
                        JOIN pg_catalog.pg_namespace n ON n.oid = k.relnamespace
                        WHERE n.nspname = wanted_schema AND k.relkind IN ('r', 'p', 'v', 'm')
                          AND NOT EXISTS (SELECT 1 FROM docent_denied d WHERE d.rel = k.oid AND d.col = 0)
                    LOOP
                        IF NOT EXISTS (SELECT 1 FROM docent_denied d WHERE d.rel = r.oid) THEN
                            EXECUTE pg_catalog.format('GRANT SELECT ON TABLE %I.%I TO %I',
                                wanted_schema, r.relname, {Sql.Text(login)});
                        ELSE
                            SELECT pg_catalog.string_agg(pg_catalog.quote_ident(a.attname), ', ' ORDER BY a.attnum)
                            INTO columns FROM pg_catalog.pg_attribute a
                            WHERE a.attrelid = r.oid AND a.attnum > 0 AND NOT a.attisdropped
                              AND NOT EXISTS (SELECT 1 FROM docent_denied d WHERE d.rel = r.oid AND d.col = a.attnum);
                            IF columns IS NOT NULL THEN
                                EXECUTE pg_catalog.format('GRANT SELECT (%s) ON TABLE %I.%I TO %I',
                                    columns, wanted_schema, r.relname, {Sql.Text(login)});
                            END IF;
                        END IF;
                    END LOOP;
                END LOOP;

                -- A grant to PUBLIC or by ownership cannot be taken from one role. Stop rather than leak.
                SELECT d.rel::pg_catalog.regclass::text INTO missing FROM docent_denied d
                WHERE CASE WHEN d.col = 0
                    THEN pg_catalog.has_any_column_privilege({Sql.Text(login)}::name, d.rel, 'SELECT')
                    ELSE pg_catalog.has_column_privilege({Sql.Text(login)}::name, d.rel, d.col::int2, 'SELECT') END
                LIMIT 1;
                IF missing IS NOT NULL THEN
                    RAISE EXCEPTION 'Docent: nothing was granted, because the login would still read denied data in %. '
                        'REVOKE SELECT on it (and its columns) FROM PUBLIC, then run this again.', missing;
                END IF;
            END
            $docent$;

            -- For the administrator: everything that is left out.
            SELECT d.rel::pg_catalog.regclass AS denied, a.attname AS "column" FROM docent_denied d
            LEFT JOIN pg_catalog.pg_attribute a ON a.attrelid = d.rel AND a.attnum = d.col ORDER BY 1, 2;

            COMMIT;

            """).ToString();
    }
}
