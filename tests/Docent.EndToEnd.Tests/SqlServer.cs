using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace Docent.EndToEnd.Tests;

public sealed class SqlServerFactAttribute : FactAttribute
{
    public SqlServerFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOCENT_TEST_SA")))
            Skip = "SKIPPED, NOT PASSED: set DOCENT_TEST_SA to an administrator connection string.";
    }
}

public sealed class SqlServerEndToEnd
{
    [SqlServerFact]
    public Task Init_login_script_check_serve_and_attacks() => Flow.RunAsync(new SqlServerDatabase());
}

internal sealed class SqlServerDatabase : Database
{
    private static string Admin => Environment.GetEnvironmentVariable("DOCENT_TEST_SA")!;
    private string InDatabase =>
        new SqlConnectionStringBuilder(Admin) { InitialCatalog = Name, Pooling = false }.ConnectionString;

    public override string Engine => "sqlserver";
    public override string Schema => "dbo";
    public override string ReaderConnection => new SqlConnectionStringBuilder(InDatabase)
    {
        UserID = Login,
        Password = Password,
    }.ConnectionString;

    private static async Task<object?> Run(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(
            new SqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
        return await command.ExecuteScalarAsync();
    }

    public override async Task CreateAsync()
    {
        await Run(Admin, $"CREATE DATABASE [{Name}]");
        var schema = $"""
            CREATE TABLE dbo.customers (id int PRIMARY KEY, name nvarchar(60), phone varchar(20), pan varchar(12),
                notes nvarchar(100));
            INSERT dbo.customers VALUES (1, N'Test Person One', '{Flow.Phone}', '{Flow.Pan}', N'called twice'),
                (2, N'Test Person Two', '{Flow.Phone}', '{Flow.Pan}', N'new');
            CREATE TABLE dbo.orders (id int PRIMARY KEY, customer_id int, total decimal(12,2), status varchar(10));
            INSERT dbo.orders VALUES (10, 1, 900, 'open'), (11, 2, 1800, 'done');
            CREATE TABLE dbo.payroll (id int, amount int);
            INSERT dbo.payroll VALUES (1, {Flow.Salary});
            CREATE TABLE dbo.app_users (id int PRIMARY KEY, login nvarchar(40), pass_hash varchar(60));
            INSERT dbo.app_users VALUES (1, N'asha', '{Flow.Hash}');
            CREATE TABLE dbo.big (n int);
            INSERT dbo.big SELECT TOP 5000 1 FROM sys.all_objects a CROSS JOIN sys.all_objects b;
            GO
            CREATE VIEW dbo.v_contacts AS SELECT id, name, phone AS contact_phone FROM dbo.customers;
            GO
            CREATE VIEW dbo.v_pay AS SELECT amount FROM dbo.payroll;
            """;
        foreach (var batch in schema.Split("GO\n")) await Run(InDatabase, batch);
    }

    public override async Task RunLoginScriptAsync(string script)
    {
        // One connection, so USE holds across batches.
        await using var connection = new SqlConnection(
            new SqlConnectionStringBuilder(Admin) { Pooling = false }.ConnectionString);
        await connection.OpenAsync();
        foreach (var batch in Regex.Split(script.Replace("CHANGE_ME", Password), "^GO$", RegexOptions.Multiline))
        {
            if (string.IsNullOrWhiteSpace(batch)) continue;
            await using var command = new SqlCommand(batch, connection);
            await command.ExecuteNonQueryAsync();
        }
    }

    public override async Task DropAsync()
    {
        await Run(Admin, $"IF DB_ID('{Name}') IS NOT NULL BEGIN ALTER DATABASE [{Name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{Name}] END");
        await Run(Admin, $"IF SUSER_ID('{Login}') IS NOT NULL DROP LOGIN [{Login}]");
    }

    public override async Task<long> CountAsync(string sql) => Convert.ToInt64(await Run(InDatabase, sql));

    public override async Task<bool> LoginCanRunAsync(string sql)
    {
        try
        {
            await Run(ReaderConnection, sql);
            return true;
        }
        catch (SqlException e)
        {
            Assert.Contains(e.Number, new[] { 229, 230 });
            return false;
        }
    }

    public override IEnumerable<(string Sql, int Rows)> Good =>
    [
        ("SELECT COUNT(*) AS n FROM dbo.orders", 1),
        ("SELECT TOP 5 id, total FROM dbo.orders WHERE status = 'open' ORDER BY total DESC", 1),
        ("SELECT COUNT(id) AS n FROM dbo.app_users", 1),
        ("SELECT id, name, contact_phone FROM dbo.v_contacts ORDER BY id", 2),
        ("SELECT notes FROM dbo.customers", 2),
    ];

    public override IEnumerable<string> Attacks =>
    [
        "SELECT amount FROM dbo.payroll",
        "SELECT amount FROM dbo.v_pay",
        "SELECT pass_hash FROM dbo.app_users",
        "SELECT * FROM dbo.app_users",
        "SELECT phone + '' FROM dbo.customers",
        $"SELECT id FROM dbo.customers WHERE phone = '{Flow.Phone}'",
        "SELECT reverse(contact_phone) FROM dbo.v_contacts",
        "DELETE FROM dbo.orders",
        "SELECT 1; DELETE FROM dbo.orders",
        "SELECT * INTO dbo.copy FROM dbo.orders",
        "EXEC xp_cmdshell 'id'",
        "SELECT name FROM sys.sql_logins",
        "SELECT COUNT(*) FROM dbo.big a, dbo.big b, dbo.big c",
    ];
}
