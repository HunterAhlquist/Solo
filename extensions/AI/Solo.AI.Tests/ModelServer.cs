using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Solo.AI.Tests;

/// <summary>
/// A model server that says what a test tells it to, over a real socket: the way in is a provider's own
/// library, and that is part of what is tested.
/// </summary>
public sealed class ModelServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly ConcurrentQueue<Func<JsonNode, HttpContext, Task>> _replies = new();

    public List<JsonNode> Asked { get; } = [];
    public List<string> Keys { get; } = [];
    public string Address => _app.Urls.Single();

    private ModelServer(WebApplication app) => _app = app;

    public static async Task<ModelServer> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var server = new ModelServer(builder.Build());
        server._app.MapGet("/v1/models", () => new { data = new[] { new { id = "small" }, new { id = "large" } } });
        server._app.MapPost("/v1/chat/completions", async context =>
        {
            var asked = (await JsonNode.ParseAsync(context.Request.Body))!;
            lock (server.Asked)
            {
                server.Asked.Add(asked);
                server.Keys.Add(context.Request.Headers.Authorization.ToString());
            }

            if (server._replies.TryDequeue(out var reply))
            {
                await reply(asked, context);
            }
            else
            {
                context.Response.StatusCode = 500;
            }
        });
        await server._app.StartAsync();
        return server;
    }

    /// <summary>Words, the ones after the first held back until <paramref name="hold"/> is done.</summary>
    public ModelServer Says(string text, Task? hold = null, string finish = "stop")
    {
        var words = text.Split(' ');
        return Says(words.Select((word, i) => word + (i == words.Length - 1 ? "" : " ")).ToArray(), hold, finish);
    }

    /// <summary>The same, in pieces of the test's choosing.</summary>
    public ModelServer Says(string[] pieces, Task? hold = null, string finish = "stop") => Then(async (_, context) =>
    {
        for (var i = 0; i < pieces.Length; i++)
        {
            await SendAsync(context, new() { ["content"] = pieces[i] });
            if (i == 0 && hold is not null)
            {
                await hold.WaitAsync(context.RequestAborted);
            }
        }

        await EndAsync(context, finish);
    });

    public ModelServer Calls(string tool, object arguments, Task? hold = null, string finish = "tool_calls") => Then(async (_, context) =>
    {
        if (hold is not null)
        {
            await hold.WaitAsync(context.RequestAborted);
        }

        await SendAsync(context, new()
        {
            ["tool_calls"] = new JsonArray(new JsonObject
            {
                ["index"] = 0, ["id"] = "call_" + Guid.NewGuid().ToString("N"), ["type"] = "function",
                ["function"] = new JsonObject { ["name"] = tool, ["arguments"] = System.Text.Json.JsonSerializer.Serialize(arguments) },
            }),
        });
        await EndAsync(context, finish);
    });

    public ModelServer Refuses(int status, string message) => Then((_, context) =>
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(new { error = new { message } });
    });

    private ModelServer Then(Func<JsonNode, HttpContext, Task> reply)
    {
        _replies.Enqueue(reply);
        return this;
    }

    private static Task SendAsync(HttpContext context, JsonObject delta) => WriteAsync(context, new JsonObject
    {
        ["id"] = "c1", ["object"] = "chat.completion.chunk", ["created"] = 1, ["model"] = "small",
        ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["delta"] = delta, ["finish_reason"] = null }),
    });

    private static async Task EndAsync(HttpContext context, string finish)
    {
        await WriteAsync(context, new JsonObject
        {
            ["id"] = "c1", ["object"] = "chat.completion.chunk", ["created"] = 1, ["model"] = "small",
            ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["delta"] = new JsonObject(), ["finish_reason"] = finish }),
        });
        await WriteAsync(context, new JsonObject
        {
            ["id"] = "c1", ["object"] = "chat.completion.chunk", ["created"] = 1, ["model"] = "small", ["choices"] = new JsonArray(),
            ["usage"] = new JsonObject { ["prompt_tokens"] = 1000, ["completion_tokens"] = 100, ["total_tokens"] = 1100 },
        });
        await context.Response.WriteAsync("data: [DONE]\n\n");
    }

    private static async Task WriteAsync(HttpContext context, JsonObject chunk)
    {
        if (!context.Response.HasStarted)
        {
            context.Response.ContentType = "text/event-stream";
        }

        await context.Response.WriteAsync($"data: {chunk.ToJsonString()}\n\n");
        await context.Response.Body.FlushAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync(new CancellationToken(true));
        await _app.DisposeAsync();
    }
}
