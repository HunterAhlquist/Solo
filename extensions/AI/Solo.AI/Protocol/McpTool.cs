using System.Text.Json;
using System.Text.Json.Nodes;
using Solo.AI.Rest;
using Solo.Shared;
using Solo.Shared.Dtos;

namespace Solo.AI.Protocol;

/// <summary>One MCP tool: what a client sees in <c>tools/list</c>, and what runs on <c>tools/call</c>.</summary>
/// <param name="ReadOnly">
/// The tool only ever sends GETs. Clients are told, and many then run it without asking; a tool that
/// changes something must never carry it.
/// </param>
/// <param name="Shows">Its result is a picture, as <see cref="McpPicture"/> takes it apart.</param>
public sealed record McpTool(
    string Name,
    string Title,
    string Description,
    JsonObject InputSchema,
    Func<JsonObject, CancellationToken, Task<JsonNode?>> Handler,
    bool ReadOnly = false,
    bool Shows = false);

/// <summary>A picture out of a tool's result, and what else the result says about it.</summary>
/// <param name="Data">Its bytes in base64, which is how both MCP and the result have them.</param>
public sealed record McpPicture(JsonObject About, string Name, string MediaType, string Data, int Width, int Height)
{
    /// <summary>Null when there is no picture in it.</summary>
    public static McpPicture? Of(McpTool tool, JsonNode? result)
    {
        if (!tool.Shows || result is not JsonObject all || all["data"]?.GetValue<string>() is not { Length: > 0 } data ||
            all["contentType"]?.GetValue<string>() is not { } type)
        {
            return null;
        }

        // Beside a picture its bytes as text would only be read, at a token for every few of them.
        var about = all.DeepClone().AsObject();
        about.Remove("data");
        return new(about, all["name"]?.GetValue<string>() ?? "picture", type, data, all["width"]?.GetValue<int>() ?? 0, all["height"]?.GetValue<int>() ?? 0);
    }
}
