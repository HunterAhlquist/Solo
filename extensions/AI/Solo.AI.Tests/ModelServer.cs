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

    /// <summary>
    /// What it does when it is shown the picture that tells whether a model can see: names the number, says
    /// something else as one does that never got it, or refuses with what is written here. Answered apart from
    /// the others, and counted, because it isn't a question anybody asked.
    /// </summary>
    public string Sight { get; set; } = "refuse: this model does not support image input";
    public int Shown { get; private set; }

    /// <summary>What it waits for before it says what it sees.</summary>
    public Task? SightHold { get; set; }

    /// <summary>
    /// What it refuses everything with a picture in it with, however often it is asked: the library asks again
    /// by itself after some of these, and a server that can't take a picture can't the second time either. With 0 it hangs up instead, as one that a picture has brought down.
    /// </summary>
    public int? NoPictures { get; set; }
    public int? ModelsResponseBytes { get; set; }

    private ModelServer(WebApplication app) => _app = app;

    public static async Task<ModelServer> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var server = new ModelServer(builder.Build());
        server._app.MapGet("/v1/models", async context =>
        {
            if (server.ModelsResponseBytes is { } oversized)
            {
                context.Response.ContentType = "application/json";
                var chunk = new byte[16 * 1024];
                Array.Fill(chunk, (byte)' ');
                for (var written = 0; written < oversized; written += chunk.Length)
                {
                    await context.Response.Body.WriteAsync(chunk.AsMemory(0, Math.Min(chunk.Length, oversized - written)), context.RequestAborted);
                }

                return;
            }

            await context.Response.WriteAsJsonAsync(new { data = new[] { new { id = "small" }, new { id = "large" } } });
        });
        server._app.MapPost("/v1/chat/completions", async context =>
        {
            var asked = (await JsonNode.ParseAsync(context.Request.Body))!;
            if (asked["tools"] is null && asked.ToJsonString().Contains("image_url", StringComparison.Ordinal))
            {
                server.Shown++;
                if (server.SightHold is { } hold)
                {
                    await hold.WaitAsync(context.RequestAborted);
                }

                if (server.Sight.StartsWith("refuse: ", StringComparison.Ordinal))
                {
                    context.Response.StatusCode = 400;
                    await context.Response.WriteAsJsonAsync(new { error = new { message = server.Sight[8..] } });
                    return;
                }

                await SendAsync(context, new() { ["content"] = server.Sight });
                await EndAsync(context, "stop");
                return;
            }

            lock (server.Asked)
            {
                server.Asked.Add(asked);
                server.Keys.Add(context.Request.Headers.Authorization.ToString());
            }

            if (server.NoPictures is { } status && asked.ToJsonString().Contains("image_url", StringComparison.Ordinal))
            {
                if (status == 0)
                {
                    context.Abort();
                    return;
                }

                context.Response.StatusCode = status;
                await context.Response.WriteAsJsonAsync(new { error = new { message = "cannot decode it" } });
            }
            else if (server._replies.TryDequeue(out var reply))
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

    /// <summary>Begins to answer, and stops there.</summary>
    public ModelServer BreaksOff() => Then((_, context) => SendAsync(context, new() { ["role"] = "assistant", ["content"] = "" }));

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
