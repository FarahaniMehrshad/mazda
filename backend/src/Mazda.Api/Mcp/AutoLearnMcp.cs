using System.Text.Json;
using System.Text.Json.Nodes;
using Mazda.Application.Modules.AutoLearn;

namespace Mazda.Api.Mcp;

/// <summary>
/// The MCP server a "learn automatically" agent uses: one endpoint per run,
/// <c>POST /api/autolearn/{runId}/mcp</c>, Streamable HTTP JSON-RPC (plain
/// JSON answers, no sessions). Authorized by the current task's bearer token,
/// which exists only in memory while that task runs; no user login. Its tools
/// act only on the run's attached tab, through <see cref="AutoLearnToolbox"/>.
/// </summary>
public static class AutoLearnMcp
{
    private const string DefaultProtocolVersion = "2025-06-18";

    public static void MapAutoLearnMcp(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/autolearn/{runId:guid}/mcp", HandlePost).AllowAnonymous().ExcludeFromDescription();
        // Streamable HTTP clients may open a GET stream for server messages; this server sends none.
        app.MapGet("/api/autolearn/{runId:guid}/mcp", () => Results.StatusCode(StatusCodes.Status405MethodNotAllowed))
            .AllowAnonymous().ExcludeFromDescription();
        app.MapDelete("/api/autolearn/{runId:guid}/mcp", () => Results.StatusCode(StatusCodes.Status405MethodNotAllowed))
            .AllowAnonymous().ExcludeFromDescription();
    }

    private static async Task<IResult> HandlePost(Guid runId, HttpContext ctx, AutoLearnLive live, AutoLearnToolbox toolbox, CancellationToken ct)
    {
        var bearer = BearerOf(ctx);
        // Nothing, not even the tool list, without the running task's token.
        if (live.Authorize(runId, bearer) is null)
            return Results.Json(McpServer.ErrorResponse(null, -32001, "Unauthorized: no task of this run is running with that token."),
                statusCode: StatusCodes.Status401Unauthorized);

        JsonNode? root;
        try { root = await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ct); }
        catch (JsonException) { return Results.Json(McpServer.ErrorResponse(null, -32700, "Parse error")); }

        if (root is JsonArray batch)
        {
            var answers = new JsonArray();
            foreach (var item in batch)
                if (await DispatchAsync(runId, bearer, item, toolbox, ct) is { } a) answers.Add(a);
            return answers.Count == 0 ? Results.StatusCode(StatusCodes.Status202Accepted) : Results.Json(answers);
        }
        var one = await DispatchAsync(runId, bearer, root, toolbox, ct);
        return one is null ? Results.StatusCode(StatusCodes.Status202Accepted) : Results.Json(one);
    }

    internal static async Task<JsonNode?> DispatchAsync(Guid runId, string? bearer, JsonNode? msg, AutoLearnToolbox toolbox, CancellationToken ct)
    {
        if (msg is not JsonObject obj) return McpServer.ErrorResponse(null, -32600, "Invalid Request");
        var id = obj["id"];
        var method = obj["method"] is JsonValue mv && mv.TryGetValue<string>(out var m) ? m : null;
        if (string.IsNullOrEmpty(method)) return McpServer.ErrorResponse(id, -32600, "Invalid Request");
        var isNotification = id is null;
        try
        {
            switch (method)
            {
                case "initialize":
                    return McpServer.Ok(id, Initialize(obj["params"]));
                case "tools/list":
                    return McpServer.Ok(id, new JsonObject { ["tools"] = AutoLearnToolbox.Tools() });
                case "tools/call":
                {
                    var p = obj["params"] as JsonObject;
                    var name = p?["name"] is JsonValue nv && nv.TryGetValue<string>(out var n) ? n : "";
                    var reply = await toolbox.CallAsync(runId, bearer, name, p?["arguments"] as JsonObject, ct);
                    var content = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = reply.Text } };
                    if (reply.Image is { Length: > 0 } image)
                        content.Add(new JsonObject { ["type"] = "image", ["data"] = Convert.ToBase64String(image), ["mimeType"] = "image/jpeg" });
                    return McpServer.Ok(id, new JsonObject
                    {
                        ["content"] = content,
                        ["isError"] = reply.IsError,
                    });
                }
                case "ping":
                    return McpServer.Ok(id, new JsonObject());
                case "prompts/list":
                    return McpServer.Ok(id, new JsonObject { ["prompts"] = new JsonArray() });
                case "resources/list":
                    return McpServer.Ok(id, new JsonObject { ["resources"] = new JsonArray() });
                case "resources/templates/list":
                    return McpServer.Ok(id, new JsonObject { ["resourceTemplates"] = new JsonArray() });
                default:
                    return isNotification ? null : McpServer.ErrorResponse(id, -32601, $"Method not found: {method}");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return McpServer.ErrorResponse(id, -32603, $"Internal error: {ex.Message}");
        }
    }

    /// <summary>Answers with the client's protocol version: this server's surface (tools only) is the same in all of them.</summary>
    private static JsonObject Initialize(JsonNode? p)
    {
        var version = p?["protocolVersion"] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : DefaultProtocolVersion;
        return new JsonObject
        {
            ["protocolVersion"] = version,
            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
            ["serverInfo"] = new JsonObject { ["name"] = AutoLearnToolbox.ServerName, ["version"] = "1.0.0" },
            ["instructions"] = "Browser tools for one Mazda task. Call snapshot first; call finish when done.",
        };
    }

    private static string? BearerOf(HttpContext ctx)
    {
        var h = ctx.Request.Headers.Authorization.ToString();
        return h.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? h[7..].Trim() : null;
    }
}
