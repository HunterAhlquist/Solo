using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.WebAssembly.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Solo.Client.Auth;
using Solo.Client.Components;
using Solo.Client.Pages;
using Solo.Client.State;
using Solo.Shared.Dtos;

namespace Solo.Client.Tests;

public sealed class SignInReturnUrlTests : ComponentTestBase
{
    [Theory]
    [InlineData("/projects/GAME", "/projects/GAME")]
    [InlineData("/projects/GAME/boards/MAIN?task=42#comments", "/projects/GAME/boards/MAIN?task=42#comments")]
    [InlineData("/search?q=a\\b", "/search?q=a\\b")]
    public void Keeps_safe_local_paths(string raw, string expected)
    {
        Assert.Equal(expected, SafeReturnUrl.Normalize(raw, "https://solo.example.com/"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("projects/GAME")]
    [InlineData("https://evil.example/phish")]
    [InlineData("http://evil.example/phish")]
    [InlineData("//evil.example/phish")]
    [InlineData("/\\evil.example/phish")]
    [InlineData("/foo\\bar")]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:text/html,<script>alert(1)</script>")]
    [InlineData("/projects/\r\nEvil: 1")]
    [InlineData("/projects/\u0000evil")]
    [InlineData("/signin")]
    [InlineData("/SIGNIN?returnUrl=%2Fprojects")]
    [InlineData("/signin/callback")]
    public void Rejects_external_protocol_relative_and_looping_return_urls(string? raw)
    {
        Assert.Equal("/", SafeReturnUrl.Normalize(raw, "https://solo.example.com/"));
    }

    [Theory]
    [InlineData("https://evil.example/phish")]
    [InlineData("//evil.example/phish")]
    [InlineData("/\\evil.example/phish")]
    [InlineData("javascript:alert(1)")]
    public async Task SignIn_never_navigates_off_origin_after_google_sign_in(string maliciousReturnUrl)
    {
        Services.AddSingleton(new AppConfig
        {
            Auth = new AuthConfigDto("https://accounts.google.com", "client-id", "google", true),
        });
        Services.AddSingleton<SessionExpiry>();
        Services.AddScoped<GoogleIdentityService>();

        var nav = Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo($"signin?returnUrl={Uri.EscapeDataString(maliciousReturnUrl)}");

        var page = Render<SignIn>();
        var button = page.FindComponent<GoogleSignInButton>();
        await page.InvokeAsync(() => button.Instance.OnSignedIn.InvokeAsync());

        Assert.Equal("http://localhost/", nav.Uri);
    }

    [Fact]
    public void SignIn_oidc_login_keeps_valid_local_return_url_and_blocks_external_ones()
    {
        Services.AddSingleton(new AppConfig
        {
            Auth = new AuthConfigDto("https://login.example.test/v2.0", "client-id", "generic", true),
        });
        Services.AddSingleton<SessionExpiry>();
        Services.AddScoped<GoogleIdentityService>();

        var nav = Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo($"signin?returnUrl={Uri.EscapeDataString("https://evil.example/steal")}");

        var page = Render<SignIn>();
        page.Find("button").Click();

        Assert.Equal("http://localhost/authentication/login", nav.Uri);
        Assert.NotNull(nav.HistoryEntryState);
        Assert.DoesNotContain("evil.example", nav.HistoryEntryState, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"returnUrl\":\"http://localhost/\"", nav.HistoryEntryState, StringComparison.OrdinalIgnoreCase);
    }
}
