using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Solo.AI.Rest;

namespace Solo.AI.Protocol;

/// <summary>
/// The JSON-RPC half of the MCP endpoint: one message in, one response out.
/// </summary>
/// <remarks>
/// <para><b>Stateless by design</b>, exactly as the desktop shell's local server
/// was. Every POST is answered on its own with plain JSON — no SSE stream, no
/// <c>Mcp-Session-Id</c>, no server-side session bookkeeping. MCP clients
/// re-send <c>initialize</c> whenever they need to, so the endpoint survives an
/// instance restart with nothing to reconcile, and GET — a server-push stream we
/// do not offer — can honestly answer 405.</para>
///
/// <para>Hand-rolled rather than built on the MCP C# SDK because an extension
/// only gets <c>ConfigureServices</c> and an application part: it cannot map
/// endpoints, which is how that SDK attaches its transport. The surface a
/// stateless server owes a client is small enough that the trade is worth it.</para>
/// </remarks>
public sealed class McpServer(McpToolCatalog catalog, McpPromptCatalog prompts, ILogger<McpServer> logger)
{
    /// <summary>Protocol revisions understood here, newest first.</summary>
    private static readonly string[] SupportedProtocols = ["2025-06-18", "2025-03-26", "2024-11-05"];

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public static string ProtocolVersion => SupportedProtocols[0];

    public static string ServerVersion =>
        typeof(McpServer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion.Split('+')[0]
        ?? typeof(McpServer).Assembly.GetName().Version?.ToString()
        ?? "0.0.0";

    public const int MaxBatchSize = 64;

    public IReadOnlyCollection<McpTool> Tools => catalog.Tools;

    /// <summary>
    /// Handles one message, or a batch of them. Null means "nothing to send
    /// back" — a notification, or a batch made entirely of notifications.
    /// </summary>
    public async Task<JsonNode?> HandleAsync(JsonNode? message, CancellationToken ct)
    {
        // Batches were dropped in 2025-06-18 but are still legal in the two
        // earlier revisions, and clients pinned to those send them.
        if (message is JsonArray batch)
        {
            if (batch.Count == 0)
            {
                return Error(null, -32600, "A JSON-RPC batch must not be empty.");
            }

            if (batch.Count > MaxBatchSize)
            {
                return Error(null, -32600, $"A JSON-RPC batch may contain at most {MaxBatchSize} requests.");
            }

            var responses = new JsonArray();
            foreach (var item in batch.ToArray())
            {
                if (await HandleSingleAsync(item?.DeepClone(), ct) is { } response)
                {
                    responses.Add(response);
                }
            }

            return responses.Count > 0 ? responses : null;
        }

        if (message is not JsonObject)
        {
            return Error(null, -32600, "A JSON-RPC message must be an object, or an array of objects.");
        }

        return await HandleSingleAsync(message, ct);
    }

    private async Task<JsonNode?> HandleSingleAsync(JsonNode? message, CancellationToken ct)
    {
        if (message is not JsonObject request)
        {
            return Error(null, -32600, "A JSON-RPC request must be an object.");
        }

        var id = request["id"];
        var method = request["method"]?.GetValue<string>();
        if (method is null)
        {
            return Error(id, -32600, "Missing \"method\".");
        }

        // No id means a notification: act on it, answer nothing. Replying to one
        // is a protocol violation, not a harmless extra.
        var isNotification = id is null;

        try
        {
            var result = await DispatchAsync(method, request["params"] as JsonObject, ct);
            if (isNotification)
            {
                return null;
            }

            return result is null
                ? Error(id, -32601, $"Unknown method \"{method}\".")
                : Success(id, result);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            logger.LogError(e, "MCP method {Method} failed.", method);
            return isNotification ? null : Error(id, -32603, $"{method} failed: {e.Message}");
        }
    }

    /// <summary>Null result means the method is not one this server implements.</summary>
    private async Task<JsonNode?> DispatchAsync(string method, JsonObject? parameters, CancellationToken ct) =>
        method switch
        {
            "initialize" => Initialize(parameters),
            "ping" => new JsonObject(),
            "tools/list" => ToolList(),
            "tools/call" => await CallToolAsync(parameters, ct),
            "prompts/list" => PromptList(),
            "prompts/get" => GetPrompt(parameters),
            // Lifecycle notifications: acknowledged by not failing.
            "notifications/initialized" or "notifications/cancelled" => new JsonObject(),
            _ => null,
        };

    private JsonObject Initialize(JsonObject? parameters)
    {
        // Echo the client's revision when we speak it, so a client pinned to an
        // older one is not forced to downgrade the session.
        var requested = parameters?["protocolVersion"]?.GetValue<string>();
        var agreed = requested is not null && SupportedProtocols.Contains(requested, StringComparer.Ordinal)
            ? requested
            : ProtocolVersion;

        return new JsonObject
        {
            ["protocolVersion"] = agreed,
            ["capabilities"] = new JsonObject
            {
                // No listChanged on either: both catalogs are fixed for as
                // long as the host runs (what they depend on needs a restart to
                // change), so promising change notifications would be a
                // promise never kept.
                ["tools"] = new JsonObject(),
                ["prompts"] = new JsonObject(),
            },
            ["serverInfo"] = new JsonObject
            {
                ["name"] = "solo",
                ["title"] = "Solo",
                ["version"] = ServerVersion,
            },
            ["instructions"] = catalog.Instructions,
        };
    }

    private JsonObject ToolList()
    {
        var tools = new JsonArray();
        foreach (var tool in catalog.Tools.OrderBy(t => t.Name, StringComparer.Ordinal))
        {
            var entry = new JsonObject
            {
                ["name"] = tool.Name,
                ["title"] = tool.Title,
                ["description"] = tool.Description,
                ["inputSchema"] = tool.InputSchema.DeepClone(),
            };
            // Only ever a promise that a tool changes nothing. The others are left at the protocol's own
            // assumption, that a tool may.
            if (tool.ReadOnly)
            {
                entry["annotations"] = new JsonObject { ["readOnlyHint"] = true };
            }

            tools.Add(entry);
        }

        return new JsonObject { ["tools"] = tools };
    }

    /// <summary>
    /// The workflow guides. Listed with their arguments but not their bodies —
    /// a client shows this to pick one, and shipping four full guides to render
    /// a command list would be most of a token budget for nothing.
    /// </summary>
    private JsonObject PromptList()
    {
        var list = new JsonArray();
        foreach (var prompt in prompts.Prompts.OrderBy(p => p.Name, StringComparer.Ordinal))
        {
            var arguments = new JsonArray();
            foreach (var argument in prompt.Arguments)
            {
                arguments.Add(new JsonObject
                {
                    ["name"] = argument.Name,
                    ["description"] = argument.Description,
                    ["required"] = argument.Required,
                });
            }

            var entry = new JsonObject
            {
                ["name"] = prompt.Name,
                ["title"] = prompt.Title,
                ["description"] = prompt.Description,
            };
            if (arguments.Count > 0)
            {
                entry["arguments"] = arguments;
            }

            list.Add(entry);
        }

        return new JsonObject { ["prompts"] = list };
    }

    /// <summary>
    /// One guide, as a single user message. Unlike a tool call, a bad name here
    /// is a protocol error — nothing was invoked, and there is no model-readable
    /// result to hand back that would be better than saying so.
    /// </summary>
    private JsonNode? GetPrompt(JsonObject? parameters)
    {
        var name = parameters?["name"]?.GetValue<string>()
            ?? throw new McpToolException("prompts/get needs a \"name\".");

        if (prompts.Find(name) is not { } prompt)
        {
            throw new McpToolException(
                $"Unknown prompt \"{name}\". Call prompts/list for what this server offers.");
        }

        return new JsonObject
        {
            ["description"] = prompt.Description,
            ["messages"] = new JsonArray(new JsonObject
            {
                ["role"] = "user",
                ["content"] = new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = prompt.Render(parameters?["arguments"] as JsonObject),
                },
            }),
        };
    }

    /// <summary>
    /// Runs a tool. A failure here is a <em>result</em>, not a protocol error:
    /// the model has to be able to read "that board doesn't exist" and try
    /// something else, which a JSON-RPC error would deny it.
    /// </summary>
    private async Task<JsonObject> CallToolAsync(JsonObject? parameters, CancellationToken ct)
    {
        var name = parameters?["name"]?.GetValue<string>();
        if (name is null)
        {
            return ToolError("tools/call needs a \"name\".");
        }

        if (catalog.Find(name) is not { } tool)
        {
            return ToolError($"Unknown tool \"{name}\".");
        }

        var arguments = parameters?["arguments"] as JsonObject ?? [];
        try
        {
            var result = await tool.Handler(arguments.DeepClone().AsObject(), ct);
            if (McpPicture.Of(tool, result) is { } picture)
            {
                return new JsonObject
                {
                    ["content"] = new JsonArray(
                        new JsonObject { ["type"] = "text", ["text"] = picture.About.ToJsonString(Indented) },
                        new JsonObject { ["type"] = "image", ["data"] = picture.Data, ["mimeType"] = picture.MediaType }),
                };
            }

            return new JsonObject
            {
                ["content"] = new JsonArray(new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = result is null ? "ok" : result.ToJsonString(Indented),
                }),
            };
        }
        catch (McpToolException e)
        {
            return ToolError(e.Message);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            // Unexpected: the model still gets something it can act on, but this
            // one belongs in the log with a stack trace.
            logger.LogError(e, "MCP tool {Tool} threw.", name);
            return ToolError($"{name} failed: {e.Message}");
        }
    }

    private static JsonObject ToolError(string message) => new()
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = message }),
        ["isError"] = true,
    };

    private static JsonObject Success(JsonNode? id, JsonNode result) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id?.DeepClone(),
        ["result"] = result,
    };

    public static JsonObject Error(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id?.DeepClone(),
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
    };
}
