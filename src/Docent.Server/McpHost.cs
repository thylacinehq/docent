using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Docent.Server;

public static class McpHost
{
    public static async Task RunAsync(Session session, ITransport transport, CancellationToken ct)
    {
        var tools = new McpServerPrimitiveCollection<McpServerTool>();
        var docent = new DocentTools(session);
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
        options.Filters.Request.CallToolFilters.Add(next => async (request, token) =>
            await docent.RejectUnusableCall(request.Server, request.Params) ?? await next(request, token));
        await using var server = McpServer.Create(transport, options);
        await server.RunAsync(ct);
    }
}
