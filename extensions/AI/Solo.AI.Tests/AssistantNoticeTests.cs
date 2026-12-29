using System.Reflection;
using System.Runtime.Loader;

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

        Assert.Equal(anthropic, (string)Request("Anthropic", anthropic).Metadata.UserID);
        Assert.Equal(openai, (string)Request("OpenAI", openai).SafetyIdentifier);
        // Solo itself, trying a model.
        Assert.Null(Request("Anthropic", null).Metadata);
        Assert.Null(Request("OpenAI", null).SafetyIdentifier);
    }

    [Theory]
    [InlineData("claude-sonnet-5-6", "Claude Sonnet 5.6")]
    [InlineData("claude-opus-5", "Claude Opus 5")]
    [InlineData("claude-haiku-4-5-20251001", "Claude Haiku 4.5")]
    [InlineData("claude-opus-4-20250514", "Claude Opus 4")]
    [InlineData("claude-3-5-sonnet-20241022", "claude-3-5-sonnet-20241022")]
    [InlineData("gpt-5.2", "GPT-5.2")]
    [InlineData("openai/gpt-oss-120b", "openai/gpt-oss-120b")]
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

    private string NoticeAt(string address) => ((dynamic)Notice("For", Settings("Compatible", Guid.Empty, address: address))!).Id;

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

    private dynamic Request(string provider, string? person)
    {
        dynamic options = _package.GetType("Solo.AI.Assistant.ModelClients", true)!.GetMethod("Options")!
            .Invoke(null, [Settings(provider, Guid.Empty), null, null, person])!;
        return options.RawRepresentationFactory.DynamicInvoke(new object?[] { null });
    }

    public void Dispose() => _context.Unload();
}
