using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Docent.Server;

public static class McpHost
{
    public static Task RunAsync(Session session, ITransport transport, CancellationToken ct) =>
        RunAsync(new DocentTools(session), session, transport, ct);

    internal static async Task RunAsync(DocentTools docent, Session session, ITransport transport, CancellationToken ct)
    {
        var tools = new McpServerPrimitiveCollection<McpServerTool>();
        foreach (var tool in docent.Create()) tools.Add(tool);
        var options = new McpServerOptions
        {
            ServerInfo = new Implementation
            {
                Name = "docent",
                Version = typeof(McpHost).Assembly.GetName().Version?.ToString(3) ?? "0",
            },
            ServerInstructions = DocentTools.InstructionsFor(session.Engine),
            ToolCollection = tools,
        };
        options.Filters.Request.CallToolFilters.Add(next => (request, token) => docent.Track(token, async linked =>
            await docent.RejectUnusableCall(request.Server, request.Params) ?? await next(request, linked)));
        var server = McpServer.Create(transport, options);
        try
        {
            await server.RunAsync(ct);
        }
        finally
        {
            // Whether the client hung up or the process was told to stop: every call gets its audit entry.
            await docent.ShutdownAsync(TimeSpan.FromSeconds(15));
            // A client that no longer reads can leave a reply stuck half sent. Everything is recorded by now.
            await Task.WhenAny(server.DisposeAsync().AsTask(), Task.Delay(TimeSpan.FromSeconds(5)));
        }
    }
}
