using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Docent.Core;
using Microsoft.Data.SqlClient;

namespace Docent.SqlServer.Tests;

[Collection("sql")]
public sealed class ConnectionLossTests(ErpDatabase db)
{
    private static readonly Policy Default = new();

    private string Through(Proxy proxy, string pool) =>
        new SqlConnectionStringBuilder(db.ReaderConnection)
        {
            DataSource = $"127.0.0.1,{proxy.Port}",
            WorkstationID = pool, // its own pool
        }.ConnectionString;

    private static async Task<(string Message, long Ms)> Fails(SqlServerQueryRunner runner, string sql, Policy policy)
    {
        var clock = Stopwatch.StartNew();
        var error = await Assert.ThrowsAsync<QueryFailedException>(
            () => runner.RunAsync(sql, policy, default).WaitAsync(TimeSpan.FromSeconds(60)));
        return (error.Message, clock.ElapsedMilliseconds);
    }

    [LiveFact]
    public async Task The_time_limit_holds_when_a_pooled_connection_goes_silent()
    {
        await using var proxy = new Proxy(db.ReaderConnection);
        var runner = new SqlServerQueryRunner(Through(proxy, "silent"));
        await runner.RunAsync("SELECT 1", Default, default);
        proxy.Silent = true;

        var (message, ms) = await Fails(runner, "SELECT 1", Default with { TimeoutMs = 2000 });
        Assert.Contains("longer than 2000 ms", message);
        Assert.True(ms < 8000, $"took {ms} ms");

        // The next call must not be handed the same dead connection.
        proxy.Silent = false;
        Assert.Single((await runner.RunAsync("SELECT 1", Default, default)).Rows);
    }

    [LiveFact]
    public async Task Cancelling_returns_even_when_the_connection_is_silent()
    {
        await using var proxy = new Proxy(db.ReaderConnection);
        var runner = new SqlServerQueryRunner(Through(proxy, "cancel"));
        await runner.RunAsync("SELECT 1", Default, default);
        proxy.Silent = true;

        using var cancel = new CancellationTokenSource(300);
        var clock = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            runner.RunAsync("SELECT 1", Default, cancel.Token).WaitAsync(TimeSpan.FromSeconds(60)));
        Assert.True(clock.ElapsedMilliseconds < 8000, $"took {clock.ElapsedMilliseconds} ms");
    }

    [LiveFact]
    public async Task A_dropped_connection_is_reported_as_unreachable()
    {
        await using var proxy = new Proxy(db.ReaderConnection);
        var runner = new SqlServerQueryRunner(Through(proxy, "dropped"));
        var running = Fails(runner, "WAITFOR DELAY '00:00:20'; SELECT 1", Default);
        await Task.Delay(1500);
        proxy.Drop();
        Assert.Contains("could not be reached", (await running).Message);

        proxy.Refuse = true;
        Assert.Contains("could not be reached", (await Fails(runner, "SELECT 1", Default)).Message);
    }

    [LiveFact]
    public async Task A_killed_session_is_reported_as_unreachable()
    {
        var runner = new SqlServerQueryRunner(db.ReaderConnection);
        var running = Fails(runner, "WAITFOR DELAY '00:00:20'; SELECT 1 /*marker_kill*/", Default);
        await Task.Delay(1500);
        await db.Sa("""
            DECLARE @kill nvarchar(max) = N'';
            SELECT @kill += N'KILL ' + CAST(r.session_id AS nvarchar(10)) + N';'
            FROM sys.dm_exec_requests r CROSS APPLY sys.dm_exec_sql_text(r.sql_handle) t
            WHERE r.session_id <> @@SPID AND t.text LIKE N'%marker_kill%';
            EXEC (@kill);
            """);
        Assert.Contains("could not be reached", (await running).Message);
        Assert.Single((await runner.RunAsync("SELECT 1", Default, default)).Rows);
    }

    [LiveFact]
    public async Task An_untrusted_certificate_is_explained()
    {
        var strict = new SqlConnectionStringBuilder(db.ReaderConnection)
        {
            TrustServerCertificate = false,
            Encrypt = SqlConnectionEncryptOption.Mandatory,
        }.ConnectionString;
        var message = (await Fails(new SqlServerQueryRunner(strict), "SELECT 1", Default)).Message;
        var report = (await new SqlServerPreflight(strict).CheckAsync(default)).Text;
        foreach (var text in new[] { message, report })
        {
            Assert.Contains("certificate", text);
            Assert.Contains("TrustServerCertificate=True", text);
            Assert.Contains("impersonate", text);
        }
    }

    /// <summary>Stands between the client and the server, and can go silent, drop or refuse.</summary>
    private sealed class Proxy : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly List<TcpClient> _sockets = [];
        private readonly CancellationTokenSource _stop = new();
        private readonly string _host;
        private readonly int _port;

        public volatile bool Silent;
        public volatile bool Refuse;
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public Proxy(string connectionString)
        {
            var parts = new SqlConnectionStringBuilder(connectionString).DataSource.Replace("tcp:", "").Split(',');
            _host = parts[0];
            _port = parts.Length > 1 ? int.Parse(parts[1]) : 1433;
            _listener.Start();
            _ = Accept();
        }

        private async Task Accept()
        {
            while (!_stop.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                if (Refuse) { client.Dispose(); continue; }
                var server = new TcpClient();
                await server.ConnectAsync(_host, _port);
                // A connection made while the link is silent gets nothing either.
                lock (_sockets) _sockets.AddRange([client, server]);
                _ = Pump(client, server);
                _ = Pump(server, client);
            }
        }

        private async Task Pump(TcpClient from, TcpClient to)
        {
            var buffer = new byte[8192];
            var dead = false;
            try
            {
                int read;
                while ((read = await from.GetStream().ReadAsync(buffer, _stop.Token)) > 0)
                {
                    // Once silent, a connection stays dead, as one behind a lost route does.
                    dead |= Silent;
                    if (!dead) await to.GetStream().WriteAsync(buffer.AsMemory(0, read), _stop.Token);
                }
                to.Dispose();
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException
                or InvalidOperationException or SocketException) { }
        }

        public void Drop()
        {
            lock (_sockets)
            {
                foreach (var socket in _sockets) socket.Dispose();
                _sockets.Clear();
            }
        }

        public ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            Drop();
            return ValueTask.CompletedTask;
        }
    }
}
