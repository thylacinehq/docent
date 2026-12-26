using Docent.Core;
using Npgsql;

namespace Docent.Postgres.Tests;

internal static class Live
{
    public const string Variable = "DOCENT_TEST_PG";
    public static string? Admin => Environment.GetEnvironmentVariable(Variable);
    public const string SkipReason = "SKIPPED, NOT PASSED: set DOCENT_TEST_PG to a superuser connection string.";
}

public sealed class LiveFactAttribute : FactAttribute
{
    public LiveFactAttribute()
    {
        if (string.IsNullOrEmpty(Live.Admin)) Skip = Live.SkipReason;
    }
}

public sealed class LiveTheoryAttribute : TheoryAttribute
{
    public LiveTheoryAttribute()
    {
        if (string.IsNullOrEmpty(Live.Admin)) Skip = Live.SkipReason;
    }
}

/// <summary>A small fake ERP with its own database and logins made by the real least-privilege script.</summary>
public sealed class Server : IAsyncLifetime
{
    private readonly string _id = Guid.NewGuid().ToString("N")[..8];
    public readonly string Password = "Rd-" + Guid.NewGuid().ToString("N");

    public string Database => "docent_erp_" + _id;
    public string Login => "docent_reader_" + _id;
    public string DenyLogin => "docent_deny_" + _id;

    public string AdminConnection { get; private set; } = "";
    public string Reader { get; private set; } = "";
    public string DenyReader { get; private set; } = "";

    private static TableName T(string name, string schema = "public") => new(schema, name);

    public static readonly TableName[] DeniedTables = [T("dn_pay"), T("dn \"'odd", "dn s"), T("dn_part_2"), T("dn_kid")];
    public static readonly ColumnName[] DeniedColumns =
        [new(T("dn_cust"), "secret"), new(T("dn_cust"), "Odd \"' col"), new(T("dn_ptab"), "hidden")];

    public async Task InitializeAsync()
    {
        if (string.IsNullOrEmpty(Live.Admin)) return;

        await Execute(Live.Admin, $"CREATE DATABASE {Database}");
        AdminConnection = new NpgsqlConnectionStringBuilder(Live.Admin) { Database = Database, Pooling = false }
            .ConnectionString;
        await Admin(Schema);

        await Script(Login, ["public", "dn s"], [], []);
        await Script(DenyLogin, ["public", "dn s"], DeniedTables, DeniedColumns);
        Reader = As(Login);
        DenyReader = As(DenyLogin);

        // Other databases give PUBLIC TEMPORARY, which the preflight reports as a note only.
    }

    public string As(string login) => new NpgsqlConnectionStringBuilder(AdminConnection)
    {
        Username = login,
        Password = Password,
    }.ConnectionString;

    public Task Script(string login, string[] schemas, TableName[] tables, ColumnName[] columns) =>
        Admin(PostgresLoginScript.For(Database, login, schemas, tables, columns).Replace("CHANGE_ME", Password));

    public async Task DisposeAsync()
    {
        if (string.IsNullOrEmpty(Live.Admin) || AdminConnection == "") return;
        await Execute(Live.Admin, $"DROP DATABASE {Database} WITH (FORCE)");
        foreach (var login in new[] { Login, DenyLogin }) await Execute(Live.Admin, $"DROP ROLE IF EXISTS {login}");
    }

    public Task Admin(string sql) => Execute(AdminConnection, sql);

    public async Task<object?> Scalar(string sql)
    {
        await using var connection = new NpgsqlConnection(AdminConnection);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync();
    }

    public static async Task Execute(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(
            new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 120 };
        await command.ExecuteNonQueryAsync();
    }

    // All names and values are invented.
    private const string Schema = """
        CREATE TABLE empmst01 (empno int PRIMARY KEY, empnm text, panno varchar(10), bassal numeric(12,2));
        CREATE TABLE salhdr (docno int PRIMARY KEY, empno int, netamt numeric(12,2), remark text);
        INSERT INTO empmst01 VALUES (1, 'Test Person One', 'ABCDE1234F', 1000), (2, 'Test Person Two', 'CANARY999Z', 2000);
        INSERT INTO salhdr VALUES (10, 1, 900, 'ok'), (11, 2, 1800, 'ok');
        CREATE VIEW vw_emp AS SELECT empno, empnm, panno FROM empmst01;
        CREATE VIEW vw_pay AS SELECT e.empnm, s.netamt FROM vw_emp e JOIN salhdr s ON s.empno = e.empno;
        CREATE MATERIALIZED VIEW mv_pay AS SELECT empno, netamt FROM salhdr;
        CREATE FUNCTION fn_upper(v text) RETURNS text LANGUAGE sql IMMUTABLE AS 'SELECT upper(v)';
        CREATE VIEW vw_userfn AS SELECT fn_upper(empnm) AS nm FROM empmst01;
        CREATE VIEW vw_xml AS SELECT query_to_xml('SELECT panno FROM empmst01', true, false, '') AS x FROM salhdr;
        CREATE VIEW vw_sys AS SELECT e.empno, r.rolname FROM empmst01 e CROSS JOIN pg_roles r;
        CREATE VIEW vw_sysonly AS SELECT relname FROM pg_class;
        CREATE VIEW vw_nobase AS SELECT 1 AS one;
        CREATE TABLE public.pg_user (id int);
        CREATE TABLE calc (a int, b int, copy int GENERATED ALWAYS AS (a) STORED, total int GENERATED ALWAYS AS (a + b) STORED);
        CREATE TABLE "Mixed" (id int);
        CREATE TABLE mixed (id int);
        CREATE TABLE twocols ("Id" int, id int);

        CREATE SCHEMA other;
        CREATE TABLE other.unreadable (id int);
        CREATE VIEW vw_overunreadable AS SELECT id FROM other.unreadable;

        CREATE SCHEMA "dn s";
        CREATE TABLE "dn s"."dn ""'odd" (id int);
        CREATE TABLE dn_pay (id int, amt int);
        INSERT INTO dn_pay VALUES (1, 100);
        CREATE TABLE dn_cust (id int PRIMARY KEY, name text, secret text, "Odd ""' col" int,
            copy text GENERATED ALWAYS AS (secret) STORED, shout text GENERATED ALWAYS AS (upper(secret)) STORED,
            safe int GENERATED ALWAYS AS (id + 1) STORED);
        INSERT INTO dn_cust VALUES (1, 'n', 'CANARY', 7);
        CREATE VIEW dn_vpay AS SELECT id FROM dn_pay;
        CREATE VIEW dn_vpay2 AS SELECT id FROM dn_vpay;
        CREATE MATERIALIZED VIEW dn_mpay AS SELECT id FROM dn_pay;
        CREATE VIEW dn_vsecret AS SELECT secret AS renamed FROM dn_cust;
        CREATE VIEW dn_vover AS SELECT renamed FROM dn_vsecret;
        CREATE VIEW dn_vstar AS SELECT * FROM dn_cust;
        CREATE VIEW dn_vcopy AS SELECT copy FROM dn_cust;
        CREATE VIEW dn_vrow AS SELECT c::text AS whole FROM dn_cust c;
        CREATE VIEW dn_vjson AS SELECT to_json(c.*) AS whole FROM dn_cust c;
        CREATE VIEW dn_vwhere AS SELECT id FROM dn_cust WHERE secret <> '';
        CREATE VIEW dn_vcte AS WITH x AS (SELECT secret AS s FROM dn_cust) SELECT s FROM x;
        CREATE VIEW dn_vsub AS SELECT (SELECT max(secret) FROM dn_cust) AS m FROM salhdr;
        CREATE VIEW dn_vinvoker WITH (security_invoker = true) AS SELECT secret FROM dn_cust;
        CREATE VIEW dn_vname AS SELECT id, name FROM dn_cust;
        CREATE VIEW dn_vjoin AS SELECT j::text AS whole FROM (dn_cust c JOIN salhdr s ON s.empno = c.id) j;
        CREATE VIEW dn_vnatural AS SELECT docno FROM salhdr NATURAL JOIN (SELECT secret AS remark FROM dn_cust) c;
        CREATE FUNCTION fn_secret() RETURNS text LANGUAGE plpgsql STABLE AS 'BEGIN RETURN (SELECT max(secret) FROM public.dn_cust); END';
        CREATE VIEW dn_vfn AS SELECT fn_secret() AS s FROM salhdr;
        CREATE MATERIALIZED VIEW dn_mfn AS SELECT fn_secret() AS s;
        CREATE MATERIALIZED VIEW dn_mover AS SELECT s FROM dn_vfn;
        CREATE MATERIALIZED VIEW dn_mxml AS SELECT query_to_xml('SELECT secret FROM public.dn_cust', true, false, '') AS x;

        CREATE TABLE dn_part (id int, region int) PARTITION BY LIST (region);
        CREATE TABLE dn_part_1 PARTITION OF dn_part FOR VALUES IN (1);
        CREATE TABLE dn_part_2 PARTITION OF dn_part FOR VALUES IN (2);
        CREATE TABLE dn_ptab (id int, hidden text, k int) PARTITION BY LIST (k);
        CREATE TABLE dn_ptab_1 PARTITION OF dn_ptab FOR VALUES IN (1);
        CREATE TABLE dn_base (id int);
        CREATE TABLE dn_kid (extra int) INHERITS (dn_base);

        CREATE TABLE plain_part (id int, region int) PARTITION BY LIST (region);
        CREATE TABLE plain_part_1 PARTITION OF plain_part FOR VALUES IN (1);
        CREATE VIEW vw_child AS SELECT id FROM plain_part_1;
        ANALYZE;
        """;
}

[CollectionDefinition("pg")]
public sealed class PgCollection : ICollectionFixture<Server>;
