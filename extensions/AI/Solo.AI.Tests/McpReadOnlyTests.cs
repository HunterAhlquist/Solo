using System.Net;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Solo.AI.Tests;

/// <summary>
/// What <c>readOnlyHint</c> promises. Many clients run a tool that carries it without asking the
/// person, so a tool that writes must never have it — checked by running every one of them.
/// </summary>
public sealed class McpReadOnlyTests : IDisposable
{
    private readonly AssemblyLoadContext _context = new("mcp-read-only-test", isCollectible: true);
    private readonly RecordingHandler _http = new();
    private readonly ServiceProvider _services;
    private readonly object _server;
    private readonly MethodInfo _handle;

    public McpReadOnlyTests()
    {
        var assembly = _context.LoadFromAssemblyPath(Path.Combine(
            SoloApiFactory.PackageDirectory("mcp"), "server", "Solo.AI.dll"));
        Type Type(string name) => assembly.GetType(name, throwOnError: true)!;
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton<IHttpClientFactory>(new Factory(_http));
        services.AddSingleton<IHttpContextAccessor>(new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        services.AddSingleton<IServer>(new NoServer());
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection([new("Mcp:ApiBaseUrl", "http://solo.test/")]).Build());
        // An instance with Design Docs, so that its tools are held to this too.
        services.AddSingleton<EndpointDataSource>(new DefaultEndpointDataSource(new[] { "projects/{projectId:guid}/outline", "notes/{key}/picture" }
            .Select(route => new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse("/api/ext/design-docs/" + route),
                0, EndpointMetadataCollection.Empty, null))));
        foreach (var name in new[] { "Rest.SoloRestClient", "Protocol.McpPromptCatalog", "Protocol.DesignDocsRoutes", "Protocol.McpToolCatalog" })
        {
            services.AddSingleton(Type($"Solo.AI.{name}"));
        }

        _services = services.BuildServiceProvider();
        var server = Type("Solo.AI.Protocol.McpServer");
        _server = ActivatorUtilities.CreateInstance(_services, server);
        _handle = server.GetMethod("HandleAsync")!;
    }

    [Fact]
    public async Task Every_tool_that_says_it_is_read_only_sends_nothing_but_gets()
    {
        var tools = (await Call("tools/list"))["tools"]!.AsArray();
        var readers = tools.Where(t => t!["annotations"]?["readOnlyHint"]?.GetValue<bool>() == true).ToList();
        foreach (var tool in readers)
        {
            _http.Methods.Clear();
            var name = tool!["name"]!.GetValue<string>();
            var result = await Call("tools/call", new JsonObject { ["name"] = name, ["arguments"] = Arguments(tool) });
            Assert.True(result["isError"] is null, $"{name}: {result["content"]![0]!["text"]}");
            Assert.True(_http.Methods.All(m => m == HttpMethod.Get), $"{name} sent {string.Join(", ", _http.Methods)}");
            Assert.True(name == "get_workflow" || _http.Methods.Count > 0, $"{name} was never exercised");
        }

        // Named, so that neither a reader losing the hint nor a writer gaining it goes unnoticed.
        Assert.Equal(
        [
            "get_me", "get_project_overview", "get_task", "get_task_llm_work", "get_workflow", "list_boards",
            "list_design_docs", "list_epic_groups", "list_epics", "list_labels", "list_llm_tasks", "list_members",
            "list_projects", "list_task_comments", "list_tasks", "read_design_doc", "search_design_docs",
            "view_design_doc_picture",
        ], readers.Select(t => t!["name"]!.GetValue<string>()));
    }

    [Theory]
    [InlineData("AZrhVmeQcFCq7RohPrIj5g")]
    [InlineData("/docs/note/AZrhVmeQcFCq7RohPrIj5g")]
    [InlineData("/docs/note/AZrhVmeQcFCq7RohPrIj5g#phase-two")]
    [InlineData("https://solo.example.com/docs/note/AZrhVmeQcFCq7RohPrIj5g?x=1")]
    public async Task A_note_is_read_from_any_form_of_its_link(string note)
    {
        await Call("tools/call", new JsonObject
        {
            ["name"] = "read_design_doc", ["arguments"] = new JsonObject { ["note"] = note },
        });
        Assert.Equal("/api/ext/design-docs/notes/AZrhVmeQcFCq7RohPrIj5g/text?offset=0", Assert.Single(_http.Paths));
    }

    [Theory]
    [InlineData("../../../users/me")]
    [InlineData("/docs/note/..%2F..%2Fusers")]
    [InlineData("Bosses/Dragon")]
    public async Task Anything_else_is_refused_before_it_reaches_a_path(string note)
    {
        var result = await Call("tools/call", new JsonObject
        {
            ["name"] = "read_design_doc", ["arguments"] = new JsonObject { ["note"] = note },
        });
        Assert.True(result["isError"]!.GetValue<bool>());
        Assert.Contains("search_design_docs", result["content"]![0]!["text"]!.GetValue<string>());
        Assert.Empty(_http.Paths);
    }

    [Theory]
    [InlineData("Boss arena.sketch")]
    [InlineData("![[Boss arena.sketch]]")]
    public async Task A_picture_is_asked_for_by_the_name_in_its_embed(string name)
    {
        await Call("tools/call", new JsonObject
        {
            ["name"] = "view_design_doc_picture",
            ["arguments"] = new JsonObject { ["note"] = "/docs/note/AZrhVmeQcFCq7RohPrIj5g", ["name"] = name },
        });
        Assert.Equal("/api/ext/design-docs/notes/AZrhVmeQcFCq7RohPrIj5g/picture?name=Boss%20arena.sketch", Assert.Single(_http.Paths));
    }

    private static JsonObject Arguments(JsonNode tool)
    {
        var arguments = new JsonObject();
        foreach (var (name, schema) in tool["inputSchema"]!["properties"]!.AsObject())
        {
            arguments[name] = name switch
            {
                "name" => "solo-recent-work",
                "arguments" => new JsonObject(),
                "query" => "boss",
                _ when schema!["type"]!.GetValue<string>() == "integer" => 5,
                _ => Guid.NewGuid().ToString(),
            };
        }

        return arguments;
    }

    private async Task<JsonNode> Call(string method, JsonObject? parameters = null)
    {
        var request = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = method, ["params"] = parameters };
        var response = await (Task<JsonNode?>)_handle.Invoke(_server, [request, CancellationToken.None])!;
        Assert.Null(response!["error"]);
        return response["result"]!;
    }

    public void Dispose()
    {
        _services.Dispose();
        _context.Unload();
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<HttpMethod> Methods { get; } = [];
        public List<string> Paths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Methods.Add(request.Method);
            Paths.Add(request.RequestUri!.PathAndQuery);
            // One open board, so that a tool that walks a project walks into it.
            var body = request.RequestUri.AbsolutePath.EndsWith("/boards", StringComparison.Ordinal)
                ? """[{"id":"7b3c1f0e-1111-4222-8333-444455556666","name":"Sprint","isOpen":true}]"""
                : "{}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class NoServer : IServer
    {
        public IFeatureCollection Features { get; } = new FeatureCollection();
        public Task StartAsync<TContext>(IHttpApplication<TContext> application, CancellationToken ct) where TContext : notnull =>
            Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
        public void Dispose()
        {
        }
    }
}
