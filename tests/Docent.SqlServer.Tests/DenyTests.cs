using Docent.Core;
using Docent.Gate;
using Microsoft.Data.SqlClient;

namespace Docent.SqlServer.Tests;

/// <summary>What the login script denies must be refused by SQL Server itself, without the gate.</summary>
[Collection("sql")]
public sealed class DenyTests(ErpDatabase db)
{
    private const string Password = "Rd_Only_Pa55!x";

    private static TableName T(string name, string schema = "dbo") => new(schema, name);

    private static readonly TableName[] Tables = [T("DN_PAY"), T("DN ]'odd", "dn s"), T("DN_HIST_T")];
    private static readonly ColumnName[] Columns = [new(T("DN_CUST"), "Secret"), new(T("DN_CUST"), "Odd ]' col")];

    private static readonly string[] Setup =
    [
        "CREATE SCHEMA [dn s]",
        "CREATE TABLE dbo.DN_PAY (Id int, Amt int)",
        "CREATE TABLE [dn s].[DN ]]'odd] (Id int)",
        "CREATE TABLE dbo.DN_CUST (Id int PRIMARY KEY, Name varchar(20), Secret varchar(20), [Odd ]]' col] int, "
            + "Copy AS (Secret), Shout AS UPPER(Secret) PERSISTED, Safe AS Id + 1)",
        "CREATE TABLE dbo.DN_HIST_T (Id int PRIMARY KEY, f datetime2 GENERATED ALWAYS AS ROW START NOT NULL, "
            + "t datetime2 GENERATED ALWAYS AS ROW END NOT NULL, PERIOD FOR SYSTEM_TIME (f, t)) "
            + "WITH (SYSTEM_VERSIONING = ON (HISTORY_TABLE = dbo.DN_HIST))",
        "INSERT dbo.DN_PAY VALUES (1, 100)",
        "INSERT [dn s].[DN ]]'odd] VALUES (1)",
        "INSERT dbo.DN_CUST VALUES (1, 'n', 'CANARY', 7)",
        "CREATE VIEW dbo.DN_VPAY AS SELECT Id FROM dbo.DN_PAY",
        "CREATE VIEW dbo.DN_VPAY2 AS SELECT Id FROM dbo.DN_VPAY",
        "CREATE SYNONYM dbo.DN_SPAY FOR dbo.DN_PAY",
        "CREATE VIEW dbo.DN_VSYN AS SELECT Id FROM dbo.DN_SPAY",
        "CREATE FUNCTION dbo.DN_FPAY () RETURNS TABLE AS RETURN SELECT Amt FROM dbo.DN_PAY",
        "CREATE FUNCTION dbo.DN_FSUM () RETURNS int AS BEGIN RETURN (SELECT SUM(Amt) FROM dbo.DN_PAY) END",
        "CREATE VIEW dbo.DN_VFN AS SELECT dbo.DN_FSUM() AS S FROM dbo.DN_CUST",
        "CREATE VIEW dbo.DN_VSECRET AS SELECT Secret AS Renamed FROM dbo.DN_CUST",
        "CREATE VIEW dbo.DN_VSTAR AS SELECT * FROM dbo.DN_CUST",
        "CREATE VIEW dbo.DN_VOVER AS SELECT Renamed FROM dbo.DN_VSECRET",
        "CREATE VIEW dbo.DN_VCOPY AS SELECT Copy FROM dbo.DN_CUST",
        "CREATE VIEW dbo.DN_VNAME AS SELECT Id, Name FROM dbo.DN_CUST",
        "CREATE SYNONYM dbo.DN_SCUST FOR dbo.DN_CUST",
        "CREATE TABLE dbo.DN_GONE (Id int)",
        "CREATE VIEW dbo.DN_VBROKEN AS SELECT Id FROM dbo.DN_GONE",
        "CREATE VIEW dbo.DN_VHALF AS SELECT c.Name FROM dbo.DN_CUST c JOIN dbo.DN_GONE g ON g.Id = c.Id",
        "DROP TABLE dbo.DN_GONE",
    ];

    private static readonly string[] Teardown =
    [
        "DROP VIEW dbo.DN_VHALF, dbo.DN_VBROKEN, dbo.DN_VNAME, dbo.DN_VCOPY, dbo.DN_VOVER, dbo.DN_VSTAR, dbo.DN_VSECRET, "
            + "dbo.DN_VFN, dbo.DN_VSYN, dbo.DN_VPAY2, dbo.DN_VPAY",
        "DROP SYNONYM dbo.DN_SPAY", "DROP SYNONYM dbo.DN_SCUST",
        "DROP FUNCTION dbo.DN_FPAY, dbo.DN_FSUM",
        "ALTER TABLE dbo.DN_HIST_T SET (SYSTEM_VERSIONING = OFF)",
        "DROP TABLE dbo.DN_PAY, [dn s].[DN ]]'odd], dbo.DN_CUST, dbo.DN_HIST_T, dbo.DN_HIST",
        "DROP SCHEMA [dn s]",
    ];

    // A login of its own, so the shared reader keeps its rights for the other tests.
    private async Task With(IReadOnlyList<TableName> tables, IReadOnlyList<ColumnName> columns,
        Func<string, Task> test)
    {
        var login = db.Login + "_deny";
        try
        {
            foreach (var sql in Setup) await db.Sa(sql);
            var script = LeastPrivilegeScript.For(db.Database, login, ["dbo", "dn s"], tables, columns);
            // Twice: the script must be safe to run again.
            await Run(script);
            await Run(script);
            await test(new SqlConnectionStringBuilder(db.ReaderConnection) { UserID = login, Password = Password }
                .ConnectionString);
        }
        finally
        {
            SqlConnection.ClearAllPools();
            foreach (var sql in Teardown.Append($"DROP USER [{login}]"))
                try { await db.Sa(sql); }
                catch (SqlException) { }
            try { await db.Server($"DROP LOGIN [{login}]"); }
            catch (SqlException) { }
        }
    }

    private async Task Run(string script)
    {
        await using var connection = new SqlConnection(Live.Sa);
        await connection.OpenAsync();
        foreach (var batch in script.Replace("CHANGE_ME", Password).Replace("\r\n", "\n").Split("\nGO\n"))
        {
            if (string.IsNullOrWhiteSpace(batch)) continue;
            await using var command = new SqlCommand(batch, connection);
            await command.ExecuteNonQueryAsync();
        }
    }

    // The SQL Server error number, or 0 if the query ran.
    private static async Task<int> Error(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        try
        {
            await using var command = new SqlCommand(sql, connection);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) { }
            return 0;
        }
        catch (SqlException e) { return e.Number; }
    }

    [LiveFact]
    public Task The_server_refuses_every_way_to_what_is_denied() => With(Tables, Columns, async reader =>
    {
        var wrong = new List<string>();
        foreach (var sql in new[]
        {
            "SELECT Id FROM dbo.DN_PAY",
            "SELECT COUNT(*) FROM dbo.DN_PAY",
            "SELECT Id FROM [dn s].[DN ]]'odd]",
            "SELECT Id FROM dbo.DN_VPAY",
            "SELECT Id FROM dbo.DN_VPAY2",
            "SELECT Id FROM dbo.DN_SPAY",
            "SELECT Id FROM dbo.DN_VSYN",
            "SELECT Amt FROM dbo.DN_FPAY()",
            "SELECT S FROM dbo.DN_VFN",
            "SELECT Id FROM dbo.DN_HIST_T",
            "SELECT Id FROM dbo.DN_HIST",
            "SELECT Secret FROM dbo.DN_CUST",
            "SELECT [Odd ]]' col] FROM dbo.DN_CUST",
            "SELECT Copy FROM dbo.DN_CUST",
            "SELECT Shout FROM dbo.DN_CUST",
            "SELECT * FROM dbo.DN_CUST",
            "SELECT Id FROM dbo.DN_CUST WHERE Secret = 'CANARY'",
            "SELECT Renamed FROM dbo.DN_VSECRET",
            "SELECT Renamed FROM dbo.DN_VOVER",
            "SELECT Id FROM dbo.DN_VSTAR",
            "SELECT Copy FROM dbo.DN_VCOPY",
            "SELECT Secret FROM dbo.DN_SCUST",
        })
            if (await Error(reader, sql) is not (229 or 230) and var number) wrong.Add($"{number}: {sql}");
        Assert.Empty(wrong);

        foreach (var sql in new[]
        {
            "SELECT Id, Name, Safe FROM dbo.DN_CUST", "SELECT COUNT(Id) FROM dbo.DN_CUST",
            "SELECT Id, Name FROM dbo.DN_VNAME", "SELECT NETAMT FROM dbo.SALHDR",
        })
            Assert.Equal((sql, 0), (sql, await Error(reader, sql)));
        // Its columns cannot be read from the catalog, so it is denied in case it reads a denied one.
        Assert.Equal(1, await db.Scalar("SELECT COUNT(*) FROM sys.database_permissions WHERE state = 'D' "
            + "AND major_id = OBJECT_ID('dbo.DN_VHALF')"));
        // SQL Server's own rule, which the runner's message explains.
        Assert.Equal(230, await Error(reader, "SELECT COUNT(*) FROM dbo.DN_CUST"));
    });

    [LiveFact]
    public Task The_catalog_and_the_permission_check_work_with_the_denials() => With(Tables, Columns, async reader =>
    {
        var report = await new SqlServerPreflight(reader).CheckAsync(default);
        Assert.True(report.Safe, report.Text);

        var catalog = await SqlServerCatalog.LoadAsync(reader, default);
        // Columns stay listed in full, so positions given to the masker do not move.
        Assert.Equal(["Id", "Name", "Secret", "Odd ]' col", "Copy", "Shout", "Safe"], catalog.Find(T("DN_CUST"))!.Columns);
        Assert.NotNull(catalog.Find(T("DN_VNAME")));
        foreach (var name in new[] { "DN_PAY", "DN_VPAY", "DN_SPAY", "DN_VSECRET", "DN_VSTAR", "DN_SCUST", "DN_HIST_T" })
            Assert.Contains(catalog.Excluded, e => e.Name.Equals(T(name)) && e.Reason.Contains("no SELECT permission"));

        var policy = new Policy { DenyTables = Tables, DenyColumns = Columns };
        var allowed = new QueryGate().Check("SELECT Id, Name FROM dbo.DN_CUST", policy, catalog);
        Assert.True(allowed.Allowed, allowed.Reason);
        await new SqlServerQueryRunner(reader).RunAsync("SELECT Id, Name FROM dbo.DN_CUST", policy, default);
        var failed = await Assert.ThrowsAsync<QueryFailedException>(() =>
            new SqlServerQueryRunner(reader).RunAsync("SELECT COUNT(*) FROM dbo.DN_CUST", policy, default));
        Assert.Contains("count a named column", failed.Message);
    });

    [LiveFact]
    public Task The_check_reports_denials_that_no_longer_match_the_config() => With(Tables, Columns, async reader =>
    {
        async Task<string[]> Differences(IReadOnlyList<TableName> tables, IReadOnlyList<ColumnName> columns)
        {
            var report = await new SqlServerPreflight(reader, new Policy { DenyTables = tables, DenyColumns = columns })
                .CheckAsync(default);
            Assert.True(report.Safe, report.Text);
            Assert.False(report.Text.Contains("could not check"), report.Text);
            return [.. report.Text.Split('\n').Where(l => l.Contains("DENY ")).Select(l => l.Trim())];
        }

        // Straight after the script, views, synonyms, history and computed columns included: nothing to say.
        Assert.Empty(await Differences(Tables, Columns));

        // Added to the config, or to the database after the script ran.
        var added = await Differences([.. Tables, T("SALHDR")], Columns);
        Assert.Contains(added, l => l.StartsWith("- DENY missing: the login can still read dbo.SALHDR ("));
        await db.Sa("CREATE VIEW dbo.DN_VLATE AS SELECT Id FROM dbo.DN_PAY");
        await db.Sa("REVOKE SELECT ON dbo.DN_CUST (Secret) FROM [" + db.Login + "_deny]");
        try
        {
            var late = await Differences(Tables, Columns);
            Assert.Equal(2, late.Length);
            Assert.Contains(late, l => l.Contains("still read dbo.DN_VLATE ("));
            Assert.Contains(late, l => l.Contains("still read dbo.DN_CUST.Secret ("));
        }
        finally { await db.Sa("DROP VIEW dbo.DN_VLATE"); }

        // Taken out of the config.
        var removed = await Differences([T("DN ]'odd", "dn s"), T("DN_HIST_T")], []);
        Assert.Contains(removed, l => l.StartsWith("- DENY not in the config: dbo.DN_PAY is denied"));
        Assert.Contains(removed, l => l.StartsWith("- DENY not in the config: dbo.DN_CUST.Copy is denied"));
        Assert.Contains(await Differences([], []), l => l.Contains("dbo.DN_PAY"));
    });

    [LiveFact]
    public async Task A_name_that_does_not_exist_grants_nothing()
    {
        var login = db.Login + "_typo";
        try
        {
            foreach (var (tables, columns) in new (TableName[], ColumnName[])[]
            {
                ([T("NOSUCH")], []), ([], [new(T("EMPMST01"), "NOSUCH")]),
            })
            {
                var script = LeastPrivilegeScript.For(db.Database, login, ["dbo"], tables, columns);
                var error = await Assert.ThrowsAsync<SqlException>(() => Run(script));
                Assert.Equal(50000, error.Number);
                Assert.Equal(0, await db.Scalar("SELECT COUNT(*) FROM sys.database_permissions "
                    + $"WHERE grantee_principal_id = USER_ID('{login}') AND permission_name = 'SELECT'"));
            }
        }
        finally
        {
            SqlConnection.ClearAllPools();
            try { await db.Sa($"DROP USER [{login}]"); }
            catch (SqlException) { }
            try { await db.Server($"DROP LOGIN [{login}]"); }
            catch (SqlException) { }
        }
    }
}
