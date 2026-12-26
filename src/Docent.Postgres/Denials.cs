using System.Text;
using Docent.Core;

namespace Docent.Postgres;

/// <summary>
/// PostgreSQL has no DENY, so what the policy denies is simply never granted. A view runs with its owner's
/// rights, so every view that reads something denied has to be left out too. This works out that list.
/// </summary>
internal static class Denials
{
    public static IReadOnlyList<(TableName Table, string? Column)> Of(
        IReadOnlyList<TableName>? tables, IReadOnlyList<ColumnName>? columns) =>
        (tables ?? []).Select(t => (Table: t, Column: (string?)null))
            .Concat((columns ?? []).Select(c => (c.Table, Column: (string?)c.Column))).ToList();

    public static string Wanted(IReadOnlyList<(TableName Table, string? Column)> denied)
    {
        if (denied.Count == 0) return "SELECT NULL::text, NULL::text, NULL::text WHERE false";
        var rows = new StringBuilder("VALUES ");
        rows.AppendJoin(", ", denied.Select(d => $"({Sql.Text(d.Table.Schema)}::text, {Sql.Text(d.Table.Name)}::text, "
            + $"{(d.Column is null ? "NULL" : Sql.Text(d.Column))}::text)"));
        return rows.ToString();
    }

    /// <summary>
    /// A query giving (rel oid, col attnum or 0 for all). Names are matched ignoring case, as the gate
    /// matches them, so it can only deny more. It reads catalogs every role may read.
    /// </summary>
    public static string Closure(IReadOnlyList<(TableName Table, string? Column)> denied) => $"""
        WITH RECURSIVE wanted(s, t, c) AS ({Wanted(denied)}),
        start(rel, col) AS (
            SELECT k.oid, COALESCE(a.attnum, 0)::int
            FROM wanted w
            JOIN pg_catalog.pg_namespace n ON pg_catalog.lower(n.nspname) = pg_catalog.lower(w.s)
            JOIN pg_catalog.pg_class k ON k.relnamespace = n.oid AND pg_catalog.lower(k.relname) = pg_catalog.lower(w.t)
                 AND k.relkind IN ('r', 'p', 'v', 'm', 'f')
            LEFT JOIN pg_catalog.pg_attribute a ON a.attrelid = k.oid AND a.attnum > 0 AND NOT a.attisdropped
                 AND pg_catalog.lower(a.attname) = pg_catalog.lower(w.c)
            WHERE w.c IS NULL OR a.attnum IS NOT NULL
            UNION ALL
            -- A function body leaves no dependency, and a materialized view stores what its owner read through
            -- it. So while anything is denied, every view that calls a user function, or a built-in that
            -- takes SQL as text, is denied too, and with it whatever is built on it.
            SELECT r.ev_class, 0
            FROM pg_catalog.pg_rewrite r
            JOIN pg_catalog.pg_class k ON k.oid = r.ev_class AND k.relkind IN ('v', 'm')
            WHERE EXISTS (SELECT 1 FROM ({Wanted(denied)}) any_denial)
              AND (EXISTS (
                    SELECT 1 FROM pg_catalog.pg_depend d
                    LEFT JOIN pg_catalog.pg_operator o
                      ON d.refclassid = 'pg_catalog.pg_operator'::pg_catalog.regclass AND o.oid = d.refobjid
                    JOIN pg_catalog.pg_proc p ON p.oid = CASE
                        WHEN d.refclassid = 'pg_catalog.pg_proc'::pg_catalog.regclass THEN d.refobjid
                        ELSE o.oprcode::pg_catalog.oid END
                    WHERE d.classid = 'pg_catalog.pg_rewrite'::pg_catalog.regclass AND d.objid = r.oid
                      -- Extension functions are taken on trust.
                      AND p.oid >= 16384 AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_depend x
                          WHERE x.classid = 'pg_catalog.pg_proc'::pg_catalog.regclass AND x.objid = p.oid AND x.deptype = 'e'))
                OR EXISTS (
                    SELECT 1 FROM pg_catalog.pg_proc p
                    WHERE p.proname ~ '^((query|table|schema|database|cursor)_to_xml|ts_stat$|ts_rewrite$)'
                      AND pg_catalog.strpos(r.ev_action::text, ':funcid ' || p.oid::text || ' ') > 0))),
        -- "If srccol of src is denied, so is dstcol of dst." 0 is the whole relation.
        edge(src, srccol, dst, dstcol, way) AS (
            -- Views and materialized views, by what their query depends on.
            SELECT d.refobjid, d.refobjsubid, r.ev_class, 0, ''
            FROM pg_catalog.pg_depend d JOIN pg_catalog.pg_rewrite r ON r.oid = d.objid
            WHERE d.classid = 'pg_catalog.pg_rewrite'::pg_catalog.regclass
              AND d.refclassid = 'pg_catalog.pg_class'::pg_catalog.regclass AND d.refobjid <> r.ev_class
            UNION ALL
            -- A whole-row reference (SELECT t FROM t, to_json(t.*)) leaves no column dependency, so a view
            -- that has one anywhere counts as reading every column (-1) of what it names.
            SELECT d.refobjid, -1, r.ev_class, 0, ''
            FROM pg_catalog.pg_depend d JOIN pg_catalog.pg_rewrite r ON r.oid = d.objid
            WHERE d.classid = 'pg_catalog.pg_rewrite'::pg_catalog.regclass
              AND d.refclassid = 'pg_catalog.pg_class'::pg_catalog.regclass AND d.refobjid <> r.ev_class
              AND pg_catalog.strpos(r.ev_action::text, ':varattno 0 ') > 0
            UNION ALL
            -- A child holds its parent's data (down), and a parent shows its children's rows without asking
            -- about the child (up).
            SELECT i.inhparent, 0, i.inhrelid, 0, 'down' FROM pg_catalog.pg_inherits i
            UNION ALL SELECT i.inhrelid, 0, i.inhparent, 0, 'up' FROM pg_catalog.pg_inherits i
            UNION ALL
            SELECT x.one, a.attnum, x.two, b.attnum, x.way
            FROM (SELECT inhparent AS one, inhrelid AS two, 'down' AS way FROM pg_catalog.pg_inherits
                  UNION ALL SELECT inhrelid, inhparent, 'up' FROM pg_catalog.pg_inherits) x
            JOIN pg_catalog.pg_attribute a ON a.attrelid = x.one AND a.attnum > 0 AND NOT a.attisdropped
            JOIN pg_catalog.pg_attribute b ON b.attrelid = x.two AND b.attname = a.attname AND NOT b.attisdropped
            UNION ALL
            -- Generated columns computed from something denied.
            SELECT d.refobjid, d.refobjsubid, f.adrelid, f.adnum::int, ''
            FROM pg_catalog.pg_attrdef f
            JOIN pg_catalog.pg_attribute a ON a.attrelid = f.adrelid AND a.attnum = f.adnum AND a.attgenerated <> ''
            JOIN pg_catalog.pg_depend d
              ON (d.classid = 'pg_catalog.pg_attrdef'::pg_catalog.regclass AND d.objid = f.oid)
              OR (d.classid = 'pg_catalog.pg_class'::pg_catalog.regclass AND d.objid = f.adrelid AND d.objsubid = f.adnum)
            WHERE d.refclassid = 'pg_catalog.pg_class'::pg_catalog.regclass AND d.refobjid = f.adrelid
              AND d.refobjsubid > 0 AND d.refobjsubid <> f.adnum),
        -- A parent denied only for a child's sake does not take the child's siblings with it.
        denied(rel, col, up_only) AS (
            SELECT rel, col, false FROM start
            UNION
            SELECT e.dst, e.dstcol::int, e.way = 'up' OR (e.way = '' AND d.up_only) FROM denied d
            JOIN edge e ON e.src = d.rel AND (d.col = 0 OR e.srccol = d.col OR e.srccol = -1)
                 AND NOT (e.way = 'down' AND d.up_only))
        SELECT DISTINCT rel, col FROM denied
        """;
}
