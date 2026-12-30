using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Solo.Api;
using Solo.Api.Auth;
using Solo.Api.Controllers;
using Solo.Api.Email;
using Solo.Api.Updates;
using Solo.Data;
using Solo.Data.Entities;
using Solo.Extensibility;
using Solo.Extensions;
using Solo.Shared.Dtos;
using Solo.Shared.Extensibility;
using Xunit;

namespace Solo.Api.Tests;

public sealed class PublicOnlyHttpHandlerTests
{
    [Fact]
    public void SocketHandler_DisablesCookiesAndAutomaticRedirects()
    {
        using var handler = PublicOnlyHttpHandler.CreateSocketHandler();

        Assert.False(handler.UseCookies);
        Assert.False(handler.AllowAutoRedirect);
    }

    [Fact]
    public async Task RedirectHandler_FollowsHttpsRedirects_IncludingRelative()
    {
        var seen = new List<Uri>();
        using var inner = new StubHandler(req =>
        {
            seen.Add(req.RequestUri!);
            return seen.Count switch
            {
                1 => Redirect(HttpStatusCode.Found, "https://cdn.example.com/step-2"),
                2 => Redirect(HttpStatusCode.MovedPermanently, "/final.png"),
                _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") },
            };
        });
        using var client = new HttpClient(new HttpsRedirectHandler(inner));

        using var response = await client.GetAsync("https://origin.example.com/start");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            [
                new Uri("https://origin.example.com/start"),
                new Uri("https://cdn.example.com/step-2"),
                new Uri("https://cdn.example.com/final.png"),
            ],
            seen);
    }

    [Fact]
    public async Task RedirectHandler_RefusesHttpsToHttpDowngrade()
    {
        using var inner = new StubHandler(_ =>
            Redirect(HttpStatusCode.Found, "http://cdn.example.com/insecure.zip"));
        using var client = new HttpClient(new HttpsRedirectHandler(inner));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.GetAsync("https://origin.example.com/manifest.json"));

        Assert.Contains("non-HTTPS", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RedirectHandler_RefusesInitialNonHttpsRequest()
    {
        using var inner = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var client = new HttpClient(new HttpsRedirectHandler(inner));

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.GetAsync("http://origin.example.com/manifest.json"));
    }

    [Fact]
    public async Task RedirectHandler_CapsRedirectHops()
    {
        var count = 0;
        using var inner = new StubHandler(_ =>
            Redirect(HttpStatusCode.Found, $"https://origin.example.com/hop/{++count}"));
        using var client = new HttpClient(new HttpsRedirectHandler(inner));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.GetAsync("https://origin.example.com/start"));

        Assert.Contains("Too many redirects", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(PublicOnlyHttpHandler.MaxRedirects + 1, count);
    }

    [Fact]
    public async Task RedirectHandler_StripsAuthorizationAcrossOrigins_AndKeepsItOnSameOrigin()
    {
        var headers = new List<(string Host, string? Auth)>();
        using var inner = new StubHandler(req =>
        {
            headers.Add((req.RequestUri!.Host, req.Headers.Authorization?.ToString()));
            return headers.Count switch
            {
                1 => Redirect(HttpStatusCode.Found, "https://provider.example.com/same-host"),
                2 => Redirect(HttpStatusCode.Found, "https://other.example.net/cross-host"),
                _ => new HttpResponseMessage(HttpStatusCode.OK),
            };
        });
        using var client = new HttpClient(new HttpsRedirectHandler(inner));
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://provider.example.com/start");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "secret-token");

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Bearer secret-token", headers[0].Auth);
        Assert.Equal("Bearer secret-token", headers[1].Auth);
        Assert.Null(headers[2].Auth);
    }

    [Fact]
    public async Task RedirectHandler_RefusesMalformedRelativeLocation_AsHttpRequestException()
    {
        var disposed = false;
        using var inner = new StubHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Found)
            {
                Content = new DisposableContent(() => disposed = true),
            };
            response.Headers.Location = new Uri("//:80/foo", UriKind.Relative);
            return response;
        });
        using var client = new HttpClient(new HttpsRedirectHandler(inner));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.GetAsync("https://origin.example.com/start"));

        Assert.Contains("invalid location", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(disposed);
    }

    [Fact]
    public async Task ReleaseFeedClient_ParsesManifestWithUtf8Bom()
    {
        var json = """{"schema":1,"server":{"version":"1.2.0"},"extensions":[]}""";
        var payload = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(json)).ToArray();
        using var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(payload),
        });

        var options = new UpdateOptions { ManifestUrl = "https://feed.invalid/release-manifest.json" };
        var feeds = new ReleaseFeedClient(
            new SingleHandlerFactory(handler),
            Options.Create(options),
            TimeProvider.System,
            NullLogger<ReleaseFeedClient>.Instance);

        var result = await feeds.GetAsync(options.ManifestUrl, force: true, CancellationToken.None);

        Assert.Null(result.Error);
        Assert.NotNull(result.Feed);
        Assert.Equal("1.2.0", result.Feed.Server?.Version);
    }

    [Fact]
    public void BoundedHttpContent_StripUtf8Bom_RemovesLeadingBomOnly()
    {
        byte[] withBom = [0xEF, 0xBB, 0xBF, (byte)'{', (byte)'}'];
        byte[] withoutBom = [(byte)'{', (byte)'}'];

        Assert.Equal(withoutBom, BoundedHttpContent.StripUtf8Bom(withBom).ToArray());
        Assert.Equal(withoutBom, BoundedHttpContent.StripUtf8Bom(withoutBom).ToArray());
    }

    [Fact]
    public async Task ExtensionRegistry_Purge_RefusesSchemaExceedingPostgresIdentifierLimit()
    {
        var options = new DbContextOptionsBuilder<SoloDbContext>().Options;
        await using var db = new SoloDbContext(options);
        var registry = new ExtensionRegistry(db, NullLogger<ExtensionRegistry>.Instance);
        var id = new string('a', 60);
        var registration = new ExtensionRegistration
        {
            ExtensionId = id,
            SchemaName = ExtensionPackageLoader.ExpectedSchema(id),
        };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => registry.PurgeAsync(registration));
        Assert.Contains("63-byte", error.Message);
    }

    [Theory]
    [InlineData("2.0.0.1", "1.0.0-rc.1", true)]
    [InlineData("1.0.0.1", "1.0.0-rc.1", true)]
    [InlineData("1.0.0-rc.1", "1.0.0.1", false)]
    [InlineData("1.0.0-rc.1", "0.9.0.1", true)]
    [InlineData("2.0.0", "not-a-version", true)]
    [InlineData("legacy", "legacy", false)]
    public void ExtensionRegistry_IsDowngrade_HandlesMixedAssemblyAndSemVerFormats(
        string seen, string offered, bool expected)
    {
        Assert.Equal(expected, ExtensionRegistry.IsDowngrade(seen, offered));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReleaseFeedClient_RefusesManifestExceedingSizeLimit(bool declareContentLength)
    {
        var oversized = new byte[ReleaseFeedClient.MaxManifestBytes + 1];
        Array.Fill(oversized, (byte)' ');
        using var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = declareContentLength
                ? new ByteArrayContent(oversized)
                : new StreamContent(new MemoryStream(oversized)),
        });

        var options = new UpdateOptions { ManifestUrl = "https://feed.invalid/release-manifest.json" };
        var feeds = new ReleaseFeedClient(
            new SingleHandlerFactory(handler),
            Options.Create(options),
            TimeProvider.System,
            NullLogger<ReleaseFeedClient>.Instance);

        var result = await feeds.GetAsync(options.ManifestUrl, force: true, CancellationToken.None);

        Assert.Null(result.Feed);
        Assert.Contains("size limit", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ExtensionSvgContent_IsServedWithIsolationPolicyAndNosniff()
    {
        var package = new ExtensionPackage
        {
            Manifest = new ExtensionManifest
            {
                Id = "svg-ext",
                Name = "SVG Ext",
                Version = "1.0.0",
                Client = "client/Svg.dll",
                SoloClientVersion = ">=1.0 <2.0",
            },
            Source = "svg-ext.zip",
            Content = new Dictionary<string, ExtensionContent>(StringComparer.OrdinalIgnoreCase)
            {
                ["icon.svg"] = new("icon.svg", "image/svg+xml", "<svg/>"u8.ToArray()),
                ["style.css"] = new("style.css", "text/css; charset=utf-8", "body{}"u8.ToArray()),
            },
        };

        var state = new ExtensionState([package], []);
        var controller = new ExtensionsController(state, null!, NullLogger<ExtensionsController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

        var svgResult = controller.GetContent("svg-ext", "icon.svg");
        Assert.IsType<FileContentResult>(svgResult);
        Assert.Equal(SecurityHeaders.IsolationPolicy, controller.Response.Headers.ContentSecurityPolicy.ToString());
        Assert.Equal("nosniff", controller.Response.Headers.XContentTypeOptions.ToString());

        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        var cssResult = controller.GetContent("svg-ext", "style.css");
        Assert.IsType<FileContentResult>(cssResult);
        Assert.Equal("nosniff", controller.Response.Headers.XContentTypeOptions.ToString());
        Assert.True(string.IsNullOrEmpty(controller.Response.Headers.ContentSecurityPolicy));
    }

    [Fact]
    public async Task ExtensionRegistry_Purge_RefusesInvalidExtensionId()
    {
        var options = new DbContextOptionsBuilder<SoloDbContext>().Options;
        await using var db = new SoloDbContext(options);
        var registry = new ExtensionRegistry(db, NullLogger<ExtensionRegistry>.Instance);
        var malicious = new ExtensionRegistration
        {
            ExtensionId = "bad\"; DROP TABLE \"Users\"; --",
            SchemaName = "ext_bad\"; DROP TABLE \"Users\"; --",
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => registry.PurgeAsync(malicious));
    }

    [Fact]
    public void EmailType_GenericOnlyFontFamily_HasNoLeadingComma()
    {
        var theme = new ThemeDto
        {
            Id = "test",
            Name = "Test",
            Typography = new ThemeTypographyDto
            {
                FontFamily = ["sans-serif"],
                HeadingFontFamily = ["monospace"],
            },
        };

        var type = EmailType.From(theme);

        Assert.False(type.Body.StartsWith(','), type.Body);
        Assert.False(type.Heading.StartsWith(','), type.Heading);
        Assert.Contains("monospace", type.Heading);
    }

    private static HttpResponseMessage Redirect(HttpStatusCode status, string location)
    {
        var response = new HttpResponseMessage(status);
        response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
        return response;
    }

    [Fact]
    public async Task ProviderPictures_UserInfoBodyTimeout_ReturnsUnavailable()
    {
        using var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new HangingStream()),
        });
        var discovery = new ProviderDiscovery(_ => Task.FromResult<string?>("https://login.example.com/userinfo"));
        var importer = new ProviderPictures(
            discovery,
            new TimeoutHandlerFactory(handler, TimeSpan.FromMilliseconds(50)),
            null!,
            new MemoryCache(new MemoryCacheOptions()),
            NullLogger<ProviderPictures>.Instance);
        var principal = new System.Security.Claims.ClaimsPrincipal(
            new System.Security.Claims.ClaimsIdentity([new("sub", "user-1")]));

        var result = await importer.ImportAsync(principal, Guid.NewGuid(), "token", CancellationToken.None);

        Assert.Equal(ProviderPictures.Outcome.Unavailable, result.Outcome);
    }

    private sealed class HangingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        }
    }

    private sealed class TimeoutHandlerFactory(HttpMessageHandler handler, TimeSpan timeout) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(handler, disposeHandler: false) { Timeout = timeout };
    }

    private sealed class DisposableContent(Action onDispose) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => Task.CompletedTask;
        protected override bool TryComputeLength(out long length) { length = 0; return true; }
        protected override void Dispose(bool disposing)
        {
            if (disposing) onDispose();
            base.Dispose(disposing);
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(responder(request));
    }

    private sealed class SingleHandlerFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
    }
}
