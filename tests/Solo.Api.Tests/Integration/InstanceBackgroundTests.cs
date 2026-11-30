using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Solo.Shared.Dtos;
using Xunit;

namespace Solo.Api.Tests.Integration;

/// <summary>
/// The pictures the super admin puts behind the app: one for each scheme, each in
/// place of the theme's own, served with the theme to everyone, signed in or not.
/// </summary>
[Collection("postgres")]
public sealed class InstanceBackgroundTests(PostgresFixture postgres) : IAsyncLifetime
{
    private SoloApiFactory _factory = null!;
    private HttpClient _admin = null!;

    // The smallest files each kind of picture can be: their signatures and nothing more.
    private static readonly byte[] Png = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0];
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0, 0x10, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0, 1];
    private static readonly byte[] Webp = [.."RIFF"u8, 4, 0, 0, 0, .."WEBP"u8, .."VP8 "u8];

    public async Task InitializeAsync()
    {
        if (!postgres.DockerAvailable)
        {
            return;
        }

        _factory = new SoloApiFactory(await postgres.CreateDatabaseAsync("instance_background"));
        _admin = _factory.As("admin", "admin@example.com", "Admin");
        await TestClients.CompleteSetupAsync(_admin);
    }

    public Task DisposeAsync()
    {
        _factory?.Dispose();
        return Task.CompletedTask;
    }

    private static Task<HttpResponseMessage> PutPicture(HttpClient client, string scheme, byte[] bytes, string contentType)
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        form.Add(file, "file", "background");
        return client.PutAsync($"/api/settings/background/{scheme}", form);
    }

    private async Task<InstanceSettingsDto> SetAsync(string scheme, byte[] bytes, string contentType)
    {
        var response = await PutPicture(_admin, scheme, bytes, contentType);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<InstanceSettingsDto>(TestClients.Json))!;
    }

    private Task<ThemeDto> ActiveThemeAsync() => _factory.CreateClient().GetJson<ThemeDto>("/api/themes/active");

    [SkippableFact]
    public async Task EachScheme_TakesThePlaceOfTheThemesOwn_AndIsServedToAnyone()
    {
        postgres.SkipUnlessDockerAvailable();

        var before = await ActiveThemeAsync();
        var dark = await SetAsync(BackgroundScheme.Dark, Jpeg, "image/jpeg");
        Assert.NotNull(dark.Background);
        Assert.Null(dark.BackgroundLight);

        // Only dark was put up: light keeps the theme's own, or none where the theme has none.
        var theme = await ActiveThemeAsync();
        Assert.Equal(dark.Background, theme.Background!.Image);
        Assert.Equal(before.Background?.ImageLight ?? before.Background?.Image ?? string.Empty, theme.Background.ImageLight);

        var both = await SetAsync(BackgroundScheme.Light, Webp, "image/webp");
        theme = await ActiveThemeAsync();
        Assert.Equal(both.Background, theme.Background!.Image);
        Assert.Equal(both.BackgroundLight, theme.Background.ImageLight);
        Assert.Equal(ThemeBackgroundFit.Cover, theme.Background.Fit);

        // Read without a session: a stylesheet's url() carries none.
        var picture = await _factory.CreateClient().GetAsync("/" + both.BackgroundLight);
        Assert.Equal(HttpStatusCode.OK, picture.StatusCode);
        Assert.Equal("image/webp", picture.Content.Headers.ContentType?.MediaType);
        Assert.Equal(Webp, await picture.Content.ReadAsByteArrayAsync());
    }

    [SkippableFact]
    public async Task ReplacingOrRemovingOne_DeletesTheOldPicture_AndBringsBackTheThemes()
    {
        postgres.SkipUnlessDockerAvailable();

        var before = await ActiveThemeAsync();
        var first = await SetAsync(BackgroundScheme.Dark, Png, "image/png");
        var second = await SetAsync(BackgroundScheme.Dark, Jpeg, "image/jpeg");
        Assert.NotEqual(first.Background, second.Background);
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.GetAsync("/" + first.Background)).StatusCode);

        var removed = await _admin.DeleteAsync($"/api/settings/background/{BackgroundScheme.Dark}");
        Assert.Equal(HttpStatusCode.OK, removed.StatusCode);
        Assert.Null((await removed.Content.ReadFromJsonAsync<InstanceSettingsDto>(TestClients.Json))!.Background);
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.GetAsync("/" + second.Background)).StatusCode);
        Assert.Equal(before.Background, (await ActiveThemeAsync()).Background);
    }

    [SkippableFact]
    public async Task APictureThatIsntOneOfTheKindsTaken_OrIsntWhatItSays_IsRefused()
    {
        postgres.SkipUnlessDockerAvailable();

        Assert.Equal(HttpStatusCode.BadRequest,
            (await PutPicture(_admin, BackgroundScheme.Dark, "<svg/>"u8.ToArray(), "image/svg+xml")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await PutPicture(_admin, BackgroundScheme.Dark, Png, "image/jpeg")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await PutPicture(_admin, "sepia", Png, "image/png")).StatusCode);
    }

    [SkippableFact]
    public async Task OnlyTheSuperAdmin_MayChangeIt()
    {
        postgres.SkipUnlessDockerAvailable();

        var someone = _factory.As("someone", "someone@example.com", "Someone");
        var response = await PutPicture(someone, BackgroundScheme.Dark, Png, "image/png");
        Assert.True(response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized, $"{response.StatusCode}");
        Assert.True((await someone.DeleteAsync($"/api/settings/background/{BackgroundScheme.Dark}")).StatusCode
            is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized);
    }
}
