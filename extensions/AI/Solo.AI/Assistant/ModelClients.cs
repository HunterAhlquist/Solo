using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Anthropic;
using Anthropic.Models.Beta.Messages;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Responses;
using Solo.AI.Data;

namespace Solo.AI.Assistant;

/// <summary>From the settings to something that answers.</summary>
/// <remarks>
/// Each provider's own library, all behind <see cref="IChatClient"/>. What differs between them is here
/// and nowhere else: which API, how much it should think, what is cached, and what its library leaves out.
/// </remarks>
public sealed class ModelClients(AssistantKey keys)
{
    public const string AnthropicAddress = "https://api.anthropic.com";
    public const string OpenAIAddress = "https://api.openai.com/v1";

    /// <summary>Room for a long answer and the thinking before it. The libraries' own default is about a page.</summary>
    private const int MaxOutput = 16_000;

    /// <summary>What a hosted model is taken to hold. The current ones hold more; an answer worth having needs less.</summary>
    private const int HostedContext = 200_000;

    private const int MaxModelsResponseBytes = 4 * 1024 * 1024;
    private static readonly IPAddress AwsMetadataV6 = IPAddress.Parse("fd00:ec2::254");

    // One for all, as HttpClient wants. No redirect is followed: it would take the key along to somewhere
    // nobody entered. Cookies are nobody's business here.
    private static readonly SocketsHttpHandler Wire = new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectCallback = ConnectAsync,
    };

    private static readonly HttpClient Hosted = new(Wire, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
    private static readonly HttpClient Watched =
        new(new StreamErrors(Wire), disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };

    public static string? AddressOf(AssistantSettings settings) => settings.Provider switch
    {
        AssistantProvider.Anthropic => AnthropicAddress,
        AssistantProvider.OpenAI => OpenAIAddress,
        _ => settings.Address,
    };

    /// <summary>Scheme, host and port, which is what a key is given for. Null when it isn't a web address.</summary>
    public static string? Origin(string? address) =>
        Uri.TryCreate(address?.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0
            ? uri.GetLeftPart(UriPartial.Authority).ToLowerInvariant()
            : null;

    /// <summary>Someone types the address their server shows, which is often without the path the API is under.</summary>
    private static Uri Base(AssistantSettings settings)
    {
        var uri = new Uri(AddressOf(settings)!.Trim().TrimEnd('/'));
        return settings.Provider == AssistantProvider.Compatible && uri.AbsolutePath is "/" ? new Uri(uri, "/v1") : uri;
    }

    /// <summary>
    /// Where the questions go, however it was typed. Null when it isn't a web address. With its path, unlike
    /// <see cref="Origin"/>: a gateway has one address for all it passes them on to, and tells them apart by that.
    /// </summary>
    public static string? Destination(AssistantSettings settings) =>
        Origin(AddressOf(settings)) is null ? null : Base(settings).AbsoluteUri;

    public static bool IsOwnServer(AssistantSettings settings) => settings.Provider == AssistantProvider.Compatible;

    public static int ContextOf(AssistantSettings settings) => settings.ContextTokens is > 0 and var own && IsOwnServer(settings) ? own : HostedContext;

    public IChatClient Create(AssistantSettings settings) => Create(settings, IsOwnServer(settings) ? Watched : Hosted);

    /// <param name="wire">What it is sent with.</param>
    public IChatClient Create(AssistantSettings settings, HttpClient wire)
    {
        var key = keys.Resolve(settings);
        if (settings.Provider == AssistantProvider.Anthropic)
        {
            // Everything it would otherwise look for in the environment is said here: a developer's own
            // sign-in or proxy must not be what an instance asks with.
            var client = new AnthropicClient
            {
                ApiKey = key, AuthToken = null, BaseUrl = AnthropicAddress, HttpClient = wire, Timeout = Timeout.InfiniteTimeSpan,
            };
            return client.Beta.AsIChatClient(settings.Model, MaxOutput);
        }

        var options = new OpenAIClientOptions
        {
            Endpoint = Base(settings),
            NetworkTimeout = Timeout.InfiniteTimeSpan,
            Transport = new HttpClientPipelineTransport(wire),
        };
        // A server of one's own often has no key, and the library insists on something.
        var openai = new OpenAIClient(new ApiKeyCredential(key ?? "none"), options);
        return settings.Provider == AssistantProvider.OpenAI
            ? openai.GetResponsesClient().AsIChatClient(settings.Model)
            : new PicturesApart(openai.GetChatClient(settings.Model).AsIChatClient());
    }

    /// <param name="person">Who is asking, as <see cref="AssistantNotice.PersonOf"/>. Null when it is Solo itself, trying a model.</param>
    public static ChatOptions Options(AssistantSettings settings, string? instructions, IList<AITool>? tools, string? person = null)
    {
        // A server of one's own shares its context between what it reads and what it writes.
        var output = IsOwnServer(settings) ? Math.Clamp(ContextOf(settings) / 4, 512, MaxOutput) : MaxOutput;
        return new ChatOptions
        {
            Instructions = instructions,
            Tools = tools,
            MaxOutputTokens = output,
            RawRepresentationFactory = settings.Provider switch
            {
                AssistantProvider.Anthropic => _ => new MessageCreateParams
                {
                    Model = settings.Model,
                    MaxTokens = output,
                    Messages = [],
                    // Another of theirs answers when this one declines a harmless question.
                    Betas = ["server-side-fallback-2026-07-01"],
                    Fallbacks = new Default(),
                    CacheControl = new BetaCacheControlEphemeral(),
                    Thinking = new BetaThinkingConfigAdaptive(),
                    OutputConfig = new BetaOutputConfig { Effort = Effort.Medium },
                    Metadata = person is null ? null : new BetaMetadata { UserID = person },
                },
                AssistantProvider.OpenAI => _ => new CreateResponseOptions
                {
                    // Nothing is left with them to carry on from; the conversation is sent each time, and with
                    // it what the model thought, sealed. Without that it would think it all again after each lookup.
                    StoredOutputEnabled = false,
                    IncludedProperties = { IncludedResponseProperty.ReasoningEncryptedContent },
                    ReasoningOptions = new() { ReasoningEffortLevel = "medium" },
                    SafetyIdentifier = person,
                },
                _ => null,
            },
        };
    }

    /// <summary>
    /// One piece of a reply, as every provider should have sent it.
    /// </summary>
    /// <remarks>
    /// OpenAI's reasoning comes with no role and no id, and is then filed under the message before it, a
    /// tool's. Its library also passes over the event that says a reply was cut off, and with it what the
    /// reply had cost: unread, a cut-off answer looks finished and free.
    /// </remarks>
    public static void Complete(ChatResponseUpdate piece, string messageId)
    {
        if (piece.RawRepresentation is StreamingResponseIncompleteUpdate cut)
        {
            piece.FinishReason = cut.Response.IncompleteStatusDetails?.Reason == ResponseIncompleteStatusReason.ContentFilter
                ? ChatFinishReason.ContentFilter
                : ChatFinishReason.Length;
            if (cut.Response.Usage is { } used)
            {
                piece.Contents.Add(new UsageContent(new UsageDetails
                {
                    InputTokenCount = used.InputTokenCount,
                    CachedInputTokenCount = used.InputTokenDetails?.CachedTokenCount,
                    OutputTokenCount = used.OutputTokenCount,
                }));
            }
        }

        piece.Role = ChatRole.Assistant;
        piece.MessageId = messageId;
    }

    /// <summary>The models there are to choose from, by the name each is asked for with.</summary>
    public Task<IReadOnlyList<string>> ModelsAsync(AssistantSettings settings, CancellationToken ct) =>
        ModelsAsync(settings, Hosted, ct);

    public async Task<IReadOnlyList<string>> ModelsAsync(AssistantSettings settings, HttpClient wire, CancellationToken ct)
    {
        var path = settings.Provider == AssistantProvider.Anthropic ? "/v1/models?limit=1000" : "/models";
        using var request = new HttpRequestMessage(HttpMethod.Get, Base(settings).ToString().TrimEnd('/') + path);
        if (keys.Resolve(settings) is { } key)
        {
            if (settings.Provider == AssistantProvider.Anthropic)
            {
                request.Headers.Add("x-api-key", key);
                request.Headers.Add("anthropic-version", "2023-06-01");
            }
            else
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            }
        }

        using var response = await wire.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();

        var bytes = await ReadBoundedAsync(response.Content, MaxModelsResponseBytes, ct)
            ?? throw new HttpRequestException("The model list response exceeded the 4 MB size limit.");

        // Names only, and only from where the format has them: this must not become a way to read
        // whatever else might be at an address.
        var list = JsonNode.Parse(bytes);
        return (list?["data"] as JsonArray ?? [])
            .Select(m => m?["id"] is JsonValue id && id.TryGetValue<string>(out var name) ? name : null)
            .OfType<string>().Where(name => name.Length is > 0 and <= 200)
            .Order(StringComparer.OrdinalIgnoreCase).Take(500).ToList();
    }

    private static async Task<byte[]?> ReadBoundedAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        if (content.Headers.ContentLength > maxBytes)
        {
            return null;
        }

        await using var stream = await content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > maxBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    /// <summary>
    /// Connects anywhere but to a link-local address, where a cloud keeps its machines' credentials.
    /// Private and loopback ones are the point: that is where a model of one's own is.
    /// </summary>
    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct);
        var allowed = addresses.Where(a => !IsLinkLocal(a)).ToArray();
        if (allowed.Length == 0)
        {
            throw new HttpRequestException("The Assistant doesn't connect to that address.");
        }

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(allowed, context.DnsEndPoint.Port, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public static bool IsLinkLocal(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            return IsLinkLocal(address.MapToIPv4());
        }

        if (TryExtractNat64EmbeddedIPv4(address, out var embedded))
        {
            return IsLinkLocal(embedded);
        }

        return address.IsIPv6LinkLocal ||
               address.Equals(AwsMetadataV6) ||
               (address.AddressFamily == AddressFamily.InterNetwork && address.GetAddressBytes() is [169, 254, ..]);
    }

    private static bool TryExtractNat64EmbeddedIPv4(IPAddress address, out IPAddress ipv4)
    {
        ipv4 = IPAddress.None;
        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return false;
        }

        Span<byte> bytes = stackalloc byte[16];
        if (!address.TryWriteBytes(bytes, out var written) || written != 16)
        {
            return false;
        }

        if (bytes[0] != 0x00 || bytes[1] != 0x64 || bytes[2] != 0xff || bytes[3] != 0x9b)
        {
            return false;
        }

        for (var i = 4; i < 12; i++)
        {
            if (bytes[i] != 0)
            {
                return false;
            }
        }

        ipv4 = new IPAddress(bytes[12..16]);
        return true;
    }
}
