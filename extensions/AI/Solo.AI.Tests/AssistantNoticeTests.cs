using System.Net;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;

namespace Solo.AI.Tests;

/// <summary>What a hosted provider is told of who asks. Their addresses are fixed, so no test can stand in for one: this is the request as it is made up.</summary>
public sealed class AssistantNoticeTests : IDisposable
{
    private static readonly Guid Someone = Guid.NewGuid();

    private readonly AssemblyLoadContext _context = new("assistant-notice-test", isCollectible: true);
    private readonly Assembly _package;

    public AssistantNoticeTests()
    {
        var server = Path.Combine(SoloApiFactory.PackageDirectory("mcp"), "server");
        _context.Resolving += (context, name) =>
            Path.Combine(server, name.Name + ".dll") is var path && File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
        _package = _context.LoadFromAssemblyPath(Path.Combine(server, "Solo.AI.dll"));
    }

    [Fact]
    public void A_hosted_provider_is_told_who_asks_by_a_hash_and_an_own_server_nothing()
    {
        var key = Guid.NewGuid();
        var anthropic = Person("Anthropic", key, Someone)!;
        var openai = Person("OpenAI", key, Someone)!;
        Assert.Matches("^[0-9a-f]{64}$", anthropic);
        Assert.Equal(anthropic, Person("Anthropic", key, Someone));
        Assert.Equal(4, new[] { anthropic, openai, Person("Anthropic", key, Guid.NewGuid()), Person("Anthropic", Guid.NewGuid(), Someone) }.Distinct().Count());
        Assert.Null(Person("Compatible", key, Someone));

    }

    [Fact]
    public async Task What_goes_out_says_who_asks_where_each_provider_looks_for_it()
    {
        Assert.Equal("someone", (await SentAsync("Anthropic", "someone"))["metadata"]?["user_id"]?.GetValue<string>());
        Assert.Equal("someone", (await SentAsync("OpenAI", "someone"))["safety_identifier"]?.GetValue<string>());
        Assert.DoesNotContain("someone", (await SentAsync("Compatible", "someone")).ToJsonString());
        // Solo itself, trying a model.
        Assert.Null((await SentAsync("Anthropic", null))["metadata"]?["user_id"]);
        Assert.Null((await SentAsync("OpenAI", null))["safety_identifier"]);
    }

    [Theory]
    [InlineData("claude-sonnet-5-6", "Claude Sonnet 5.6")]
    [InlineData("claude-opus-5", "Claude Opus 5")]
    [InlineData("claude-haiku-4-5-20251001", "Claude Haiku 4.5")]
    [InlineData("claude-opus-4-20250514", "Claude Opus 4")]
    [InlineData("claude-3-5-sonnet-20241022", "claude-3-5-sonnet-20241022")]
    [InlineData("gpt-5.2", "GPT-5.2")]
    [InlineData("openai/gpt-oss-120b", "openai/gpt-oss-120b")]
    [InlineData("gpt-oss-120b", "gpt-oss-120b")]
    [InlineData("gpt-", "gpt-")]
    public void A_model_goes_by_its_makers_name_for_it(string model, string name) =>
        Assert.Equal(name, Notice("NameOf", Settings("Compatible", Guid.Empty, model)));

    [Theory]
    [InlineData("https://gateway.example/openai/v1", "https://gateway.example/groq/v1", true)]
    [InlineData("https://gateway.example/v1", "https://gateway.example/V1", true)]
    [InlineData("http://10.0.0.5:1234", "http://10.0.0.5:11434", true)]
    [InlineData("http://10.0.0.5:1234", "https://10.0.0.5:1234", true)]
    // The same place, typed another way.
    [InlineData("http://studio.example:1234", " http://Studio.example:1234/v1/ ", false)]
    public void Another_address_is_asked_about_again(string before, string after, bool again) =>
        Assert.Equal(again, NoticeAt(before) != NoticeAt(after));

    [Theory]
    [InlineData("169.254.169.254", true)]
    [InlineData("::ffff:169.254.169.254", true)]
    [InlineData("64:ff9b::169.254.169.254", true)]
    [InlineData("fe80::1", true)]
    [InlineData("fd00:ec2::254", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.0.0.5", false)]
    [InlineData("64:ff9b::10.0.0.5", false)]
    [InlineData("8.8.8.8", false)]
    public void LinkLocal_and_metadata_addresses_are_blocked_including_nat64(string address, bool expected)
    {
        var models = _package.GetType("Solo.AI.Assistant.ModelClients", true)!;
        var blocked = (bool)models.GetMethod("IsLinkLocal")!.Invoke(null, [IPAddress.Parse(address)])!;
        Assert.Equal(expected, blocked);
    }

    [Fact]
    public async Task ModelsAsync_rejects_oversized_response_bodies()
    {
        var models = _package.GetType("Solo.AI.Assistant.ModelClients", true)!;
        var keys = _package.GetType("Solo.AI.Assistant.AssistantKey", true)!;
        var settings = Settings("Compatible", Guid.Empty, address: "http://model.example/v1");
        var configured = new ConfigurationBuilder().Build();
        var clients = Activator.CreateInstance(models, Activator.CreateInstance(keys, new EphemeralDataProtectionProvider(), configured));
        var oversized = new byte[(4 * 1024 * 1024) + 1];
        Array.Fill(oversized, (byte)' ');
        using var client = new HttpClient(new OversizedHandler(oversized));

        var task = (Task)models.GetMethod("ModelsAsync", [settings.GetType(), typeof(HttpClient), typeof(CancellationToken)])!
            .Invoke(clients, [settings, client, CancellationToken.None])!;

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => task);
        Assert.Contains("size limit", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class OversizedHandler(byte[] body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new MemoryStream(body)),
            });
    }

    private string NoticeAt(string address) => ((dynamic)Notice("For", Settings("Compatible", Guid.Empty, address: address), Someone)!).Id;

    private string? Person(string provider, Guid key, Guid user) => (string?)Notice("PersonOf", Settings(provider, key), user);

    private object? Notice(string method, params object[] with) =>
        _package.GetType("Solo.AI.Assistant.AssistantNotice", true)!.GetMethod(method)!.Invoke(null, with);

    private object Settings(string provider, Guid key, string model = "made-up", string? address = null)
    {
        var settings = Activator.CreateInstance(_package.GetType("Solo.AI.Data.AssistantSettings", true)!)!;
        Set("Provider", Enum.Parse(_package.GetType("Solo.AI.Data.AssistantProvider", true)!, provider));
        Set("IdKey", key);
        Set("Model", model);
        Set("Address", address);
        return settings;

        void Set(string name, object? value) => settings.GetType().GetProperty(name)!.SetValue(settings, value);
    }

    /// <summary>The body of a question as it leaves, through the provider's own library.</summary>
    private async Task<JsonNode> SentAsync(string provider, string? person)
    {
        var models = _package.GetType("Solo.AI.Assistant.ModelClients", true)!;
        var keys = _package.GetType("Solo.AI.Assistant.AssistantKey", true)!;
        var settings = Settings(provider, Guid.Empty, address: "http://model.example/v1");
        var configured = new ConfigurationBuilder().AddInMemoryCollection([new("Mcp:Assistant:ApiKey", "made-up")]).Build();
        var clients = Activator.CreateInstance(models, Activator.CreateInstance(keys, new EphemeralDataProtectionProvider(), configured));
        var wire = new Wire();
        var client = models.GetMethod("Create", [settings.GetType(), typeof(HttpClient)])!.Invoke(clients, [settings, new HttpClient(wire)])!;
        var options = models.GetMethod("Options")!.Invoke(null, [settings, null, null, person])!;
        try
        {
            // The library's own types are the package's, so none of them can be named here.
            var asks = client.GetType().GetInterfaces().Single(i => i.Name == "IChatClient").GetMethod("GetResponseAsync")!;
            var message = asks.GetParameters()[0].ParameterType.GetGenericArguments()[0];
            var role = message.Assembly.GetType("Microsoft.Extensions.AI.ChatRole", true)!.GetProperty("User")!.GetValue(null);
            var messages = Array.CreateInstance(message, 1);
            messages.SetValue(Activator.CreateInstance(message, role, "Hello"), 0);
            await (Task)asks.Invoke(client, [messages, options, CancellationToken.None])!;
        }
        catch (Exception) when (wire.Sent is not null)
        {
            // It was never going to be answered.
        }

        return JsonNode.Parse(wire.Sent!)!;
    }

    private sealed class Wire : HttpMessageHandler
    {
        public string? Sent { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sent = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{}") };
        }
    }

    public void Dispose() => _context.Unload();
}
