using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Solo.Api.Auth;
using Solo.Api.Controllers;
using Solo.Data;
using Solo.Shared.Dtos;
using Xunit;

namespace Solo.Api.Tests.Integration;

/// <summary>
/// A profile picture the ID token didn't carry — Microsoft Entra ID's — read from
/// the provider's UserInfo with the access token the sign-in hands over. The
/// provider is a stand-in at the avatar client's primary handler, so everything
/// above the socket runs as deployed.
/// </summary>
[Collection("postgres")]
public sealed class ProviderPictureTests(PostgresFixture postgres) : IAsyncLifetime
{
    private const string UserInfo = "https://login.example.com/oidc/userinfo";
    private const string GoodToken = "graph-token";
    private static readonly byte[] Png = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 7, 7, 7];

    private readonly Provider _provider = new();
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _admin = null!;
    private Guid _userId;

    public async Task InitializeAsync()
    {
        if (!postgres.DockerAvailable)
        {
            return;
        }

        var provider = _provider;
        _factory = new SoloApiFactory(await postgres.CreateDatabaseAsync("provider_pictures"))
            .WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            {
                services.AddSingleton(new ProviderDiscovery(_ => Task.FromResult<string?>(UserInfo)));
                services.AddHttpClient(AvatarConstants.HttpClient)
                    .ConfigurePrimaryHttpMessageHandler(() => new ProviderHandler(provider));
            }));
        _admin = _factory.As("admin", "admin@example.com", "Admin");
        _userId = (await TestClients.CompleteSetupAsync(_admin)).Id;
    }

    public Task DisposeAsync()
    {
        _admin?.Dispose();
        _factory?.Dispose();
        return Task.CompletedTask;
    }

    private Task<HttpResponseMessage> Import(string token = GoodToken) =>
        _admin.PostAsJsonAsync("/api/users/me/avatar/provider", new { accessToken = token });

    [SkippableFact]
    public async Task A_picture_only_the_token_can_read_is_kept_and_served_from_here()
    {
        postgres.SkipUnlessDockerAvailable();
        _provider.Picture = "https://login.example.com/v1.0/me/photo/$value";

        Assert.Equal(HttpStatusCode.OK, (await Import()).StatusCode);

        // The flag every client reads, and the bytes from the instance's own origin with no token.
        var me = await _admin.GetJson<UserDto>("/api/users/me");
        Assert.False(string.IsNullOrEmpty(me.AvatarUrl));
        _provider.Requests.Clear();
        using var anon = _factory.CreateClient();
        var avatar = await anon.GetAsync($"/api/users/{_userId}/avatar");
        Assert.Equal(HttpStatusCode.OK, avatar.StatusCode);
        Assert.Equal("image/png", avatar.Content.Headers.ContentType?.MediaType);
        Assert.Equal(Png, await avatar.Content.ReadAsByteArrayAsync());
        Assert.Empty(_provider.Requests);
    }

    [SkippableFact]
    public async Task The_same_picture_again_changes_nothing_and_none_takes_it_away()
    {
        postgres.SkipUnlessDockerAvailable();
        _provider.Picture = "https://login.example.com/v1.0/me/photo/$value";
        await Import();
        var first = (await _admin.GetJson<UserDto>("/api/users/me")).AvatarUrl;

        await Import();
        Assert.Equal(first, (await _admin.GetJson<UserDto>("/api/users/me")).AvatarUrl);

        _provider.Picture = null;
        await Import();
        Assert.Null((await _admin.GetJson<UserDto>("/api/users/me")).AvatarUrl);
        using var anon = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync($"/api/users/{_userId}/avatar")).StatusCode);
    }

    /// <summary>
    /// A picture on another host is a plain address, kept as the ID token's would be:
    /// the token goes to the provider and nowhere else.
    /// </summary>
    [SkippableFact]
    public async Task The_token_is_not_sent_to_a_picture_on_another_host()
    {
        postgres.SkipUnlessDockerAvailable();
        _provider.Picture = "https://pictures.example.net/admin.png";

        Assert.Equal(HttpStatusCode.OK, (await Import()).StatusCode);
        Assert.Equal(_provider.Picture, (await _admin.GetJson<UserDto>("/api/users/me")).AvatarUrl);

        using var anon = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync($"/api/users/{_userId}/avatar")).StatusCode);
        Assert.DoesNotContain(_provider.Requests, r => r.Host == "pictures.example.net" && r.Bearer is not null);
        Assert.Contains(_provider.Requests, r => r.Host == "pictures.example.net");
    }

    /// <summary>
    /// A provider with a picture in its ID token as well as in UserInfo: the sign-in
    /// leaves the kept picture to the import, so the import can remove it, and no
    /// image is left behind with nothing pointing at it.
    /// </summary>
    [SkippableFact]
    public async Task A_picture_in_the_ID_token_too_leaves_no_kept_image_behind()
    {
        postgres.SkipUnlessDockerAvailable();
        _provider.Picture = "https://login.example.com/v1.0/me/photo/$value";
        await Import();
        var kept = (await _admin.GetJson<UserDto>("/api/users/me")).AvatarUrl;
        Assert.StartsWith(ProviderPictures.StoredPrefix, kept);

        // Signed in again, now with a picture in the ID token: the kept one stands until the import.
        using var again = _factory.As("admin", "admin@example.com", "Admin");
        again.DefaultRequestHeaders.Add(TestAuthHandler.PictureHeader, "https://pictures.example.net/token.png");
        Assert.Equal(kept, (await again.GetJson<UserDto>("/api/users/me")).AvatarUrl);

        // The import puts the new picture in its place and takes the kept image with it.
        _provider.Picture = "https://pictures.example.net/admin.png";
        Assert.Equal(HttpStatusCode.OK,
            (await again.PostAsJsonAsync("/api/users/me/avatar/provider", new { accessToken = GoodToken })).StatusCode);
        Assert.Equal(_provider.Picture, (await _admin.GetJson<UserDto>("/api/users/me")).AvatarUrl);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SoloDbContext>();
        var keptId = ProviderPictures.StoredImageId(kept)!.Value;
        Assert.False(await db.ImageAssets.AnyAsync(a => a.Id == keptId));
    }

    /// <summary>UserInfo for some other account is not this person's picture (OIDC Core 5.3.2).</summary>
    /// <summary>
    /// A picture the provider won't hand over is a 200 that says so — the provider's status
    /// and error code — which is what a person looking at the sign-in's network log needs.
    /// </summary>
    [SkippableFact]
    public async Task A_picture_the_provider_refuses_says_why()
    {
        postgres.SkipUnlessDockerAvailable();
        _provider.Picture = "https://login.example.com/v1.0/me/photo/$value";
        _provider.PictureMissing = true;

        var response = await Import();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<ProviderPictureResult>(TestClients.Json);
        Assert.Equal("unavailable", result!.Outcome);
        Assert.Contains("404 ImageNotFound", result.Detail);
        Assert.Null((await _admin.GetJson<UserDto>("/api/users/me")).AvatarUrl);
    }

    [SkippableFact]
    public async Task UserInfo_for_another_account_is_refused()
    {
        postgres.SkipUnlessDockerAvailable();
        _provider.Picture = "https://login.example.com/v1.0/me/photo/$value";
        _provider.Subject = "someone-else";

        Assert.Equal(HttpStatusCode.BadRequest, (await Import()).StatusCode);
        Assert.Null((await _admin.GetJson<UserDto>("/api/users/me")).AvatarUrl);
    }

    [SkippableFact]
    public async Task A_token_the_provider_turns_down_is_refused()
    {
        postgres.SkipUnlessDockerAvailable();
        _provider.Picture = "https://login.example.com/v1.0/me/photo/$value";

        Assert.Equal(HttpStatusCode.BadRequest, (await Import("expired")).StatusCode);
        Assert.Null((await _admin.GetJson<UserDto>("/api/users/me")).AvatarUrl);
    }

    [SkippableFact]
    public async Task Oversized_UserInfo_response_is_refused_without_buffering_unbounded_bytes()
    {
        postgres.SkipUnlessDockerAvailable();
        _provider.OversizedUserInfo = true;
        try
        {
            var response = await Import();
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var result = await response.Content.ReadFromJsonAsync<ProviderPictureResult>(TestClients.Json);
            Assert.Equal("unavailable", result!.Outcome);
            Assert.Contains("256 KB", result.Detail);
        }
        finally
        {
            _provider.OversizedUserInfo = false;
        }
    }

    private sealed record Seen(string Host, string Path, string? Bearer);

    private sealed class Provider
    {
        public string Subject { get; set; } = "admin";
        public string? Picture { get; set; }
        /// <summary>The picture's own address answers 404, as Graph does for an account with no photo.</summary>
        public bool PictureMissing { get; set; }
        public bool OversizedUserInfo { get; set; }
        public ConcurrentBag<Seen> Requests { get; } = [];
    }

    /// <summary>
    /// The provider and the picture host: UserInfo answers the good token, its own
    /// picture answers only with it, and a picture elsewhere answers anyone.
    /// </summary>
    private sealed class ProviderHandler(Provider provider) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            var bearer = request.Headers.Authorization?.Scheme == "Bearer" ? request.Headers.Authorization.Parameter : null;
            provider.Requests.Add(new Seen(uri.Host, uri.AbsolutePath, bearer));

            if (uri.AbsoluteUri == UserInfo)
            {
                if (bearer != GoodToken)
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
                }

                if (provider.OversizedUserInfo)
                {
                    var huge = new byte[ProviderPictures.MaxUserInfoBytes + 4096];
                    Array.Fill(huge, (byte)' ');
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StreamContent(new MemoryStream(huge)),
                    });
                }

                var claims = provider.Picture is null
                    ? $$"""{"sub":"{{provider.Subject}}","name":"Admin"}"""
                    : $$"""{"sub":"{{provider.Subject}}","name":"Admin","picture":"{{provider.Picture}}"}""";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(claims, Encoding.UTF8, "application/json"),
                });
            }

            if (uri.Host == "login.example.com" && bearer != GoodToken)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            if (uri.Host == "login.example.com" && provider.PictureMissing)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent("""{"error":{"code":"ImageNotFound","message":"The photo wasn't found."}}""",
                        Encoding.UTF8, "application/json"),
                });
            }

            var content = new ByteArrayContent(Png);
            content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }
}
