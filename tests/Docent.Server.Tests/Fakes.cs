using System.IO.Pipelines;
using Docent.Core;
using Docent.Server;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Docent.Server.Tests;

internal sealed class TempDir : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("docent-test-").FullName;
    public string File(string name) => System.IO.Path.Combine(Path, name);
    public void Dispose() => Directory.Delete(Path, recursive: true);
}

internal sealed class FakeCatalog(params CatalogObject[] objects) : ICatalog
{
    public IReadOnlyList<CatalogObject> All => objects;
    public CatalogObject? Find(TableName name) => objects.FirstOrDefault(o => o.Name == name);
    public Func<IReadOnlyList<TableName>, bool> Current { get; set; } = _ => true;
    public Task<bool> IsCurrentAsync(IReadOnlyList<TableName> tables, CancellationToken ct) =>
        Task.FromResult(Current(tables));

    public static TableName T(string name) => new("dbo", name);
    public static CatalogObject Table(string name, params string[] columns) =>
        new(T(name), ObjectKind.Table, columns, [T(name)]);

    public static FakeCatalog Sample() => new(
        Table("Customer", "Id", "Name", "Phone", "Secret"),
        Table("Payroll", "Id", "Amount"),
        new CatalogObject(T("PayrollView"), ObjectKind.View, ["Id", "Amount"], [T("Payroll")]));
}

internal sealed class FakeGate : IQueryGate
{
    public GateDecision Decision { get; set; } = new(true, null, [FakeCatalog.T("Customer")], []);
    public GateDecision Check(string sql, Policy policy, ICatalog catalog) => Decision;
}

internal sealed class FakeRunner : IQueryRunner
{
    public Func<QueryResult> Result { get; set; } = () => new(["Name"], [new object?[] { "Asha" }], false, 7);
    private int _calls;
    public int Calls => _calls;
    /// <summary>Runs first, and can keep a query running.</summary>
    public Func<CancellationToken, Task> Before { get; set; } = _ => Task.CompletedTask;
    public async Task<QueryResult> RunAsync(string sql, Policy policy, CancellationToken ct)
    {
        Interlocked.Increment(ref _calls);
        await Before(ct);
        return Result();
    }
}

/// <summary>Replaces listed ordinals only; does no pattern scan.</summary>
internal sealed class FakeMasker : IResultMasker
{
    public QueryResult Mask(QueryResult result, IReadOnlyList<MaskedOutput> masked, Policy policy) => result with
    {
        Rows = [.. result.Rows.Select(r => (IReadOnlyList<object?>)r
            .Select((v, i) => masked.Any(m => m.Ordinal == i) ? "***" : v).ToArray())],
    };
}

internal sealed class FakePreflight(bool safe) : IPreflight
{
    public Task<PreflightReport> CheckAsync(CancellationToken ct) => Task.FromResult(new PreflightReport(
        safe, [safe ? "no write permission found" : "login can write"], safe ? "fake: safe" : "fake: login can write"));
}

internal sealed class MemoryAudit : IAuditLog
{
    /// <summary>Everything written, intent entries included.</summary>
    public List<AuditEntry> All { get; } = [];
    /// <summary>What happened to each call.</summary>
    public List<AuditEntry> Entries { get { lock (All) return [.. All.Where(e => e.Phase != "intent")]; } }
    public bool Fail { get; set; }
    public Task AppendAsync(AuditEntry entry, CancellationToken ct)
    {
        if (Fail) throw new IOException("disk full");
        lock (All) All.Add(entry);
        return Task.CompletedTask;
    }
}

/// <summary>A real MCP client and server joined by in-memory pipes.</summary>
internal sealed class Harness : IAsyncDisposable
{
    public FakeCatalog Catalog { get; } = FakeCatalog.Sample();
    public FakeGate Gate { get; } = new();
    public FakeRunner Runner { get; } = new();
    public MemoryAudit Audit { get; } = new();
    public StringWriter Log { get; } = new();
    public McpClient Client { get; private set; } = null!;
    private readonly CancellationTokenSource _stop = new();
    private Task _server = Task.CompletedTask;

    /// <summary>Tells the server to stop, as a signal does, and waits until it has.</summary>
    public async Task StopServerAsync()
    {
        await _stop.CancelAsync();
        try { await _server; }
        catch (OperationCanceledException) { }
    }

    public static async Task<Harness> StartAsync(Policy? policy = null, DataDictionary? dictionary = null)
    {
        var h = new Harness();
        var session = new Session(policy ?? new Policy(), h.Catalog, h.Gate, h.Runner, new FakeMasker(),
            h.Audit, dictionary ?? DataDictionary.Empty, h.Log);
        Pipe toServer = new(), toClient = new();
        h._server = McpHost.RunAsync(session,
            new StreamServerTransport(toServer.Reader.AsStream(), toClient.Writer.AsStream()), h._stop.Token);
        h.Client = await McpClient.CreateAsync(
            new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream()),
            new McpClientOptions { ClientInfo = new Implementation { Name = "test-client", Version = "1.0" } });
        return h;
    }

    public async Task<(string Text, bool Error)> CallAsync(string tool, params (string, object?)[] args)
    {
        var result = await Client.CallToolAsync(tool, args.ToDictionary(a => a.Item1, a => a.Item2));
        return (string.Concat(result.Content.OfType<TextContentBlock>().Select(c => c.Text)), result.IsError == true);
    }

    public async ValueTask DisposeAsync()
    {
        await Client.DisposeAsync();
        await _stop.CancelAsync();
        try { await _server; }
        catch (OperationCanceledException) { }
    }
}
