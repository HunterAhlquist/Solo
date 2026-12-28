using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Solo.Shared.Dtos;
using Testcontainers.PostgreSql;
using Xunit;

namespace Solo.Api.Testing;

/// <summary>
/// Replaces the OIDC bearer scheme in tests: identity claims come straight
/// from request headers, so provisioning/invites/authz run exactly as in
/// production.
/// </summary>
public sealed class TestAuthHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string Issuer = "https://test.example.com";
    public const string SubHeader = "X-Test-Sub";
    public const string EmailHeader = "X-Test-Email";
    public const string NameHeader = "X-Test-Name";

    /// <summary>Emits <c>email_verified</c> with this value, for providers that send it.</summary>
    public const string EmailVerifiedHeader = "X-Test-Email-Verified";

    /// <summary>Emits <c>nonce</c> with this value, as an ID token requested with one carries.</summary>
    public const string NonceHeader = "X-Test-Nonce";

    /// <summary>Emits <c>picture</c> with this value, as Google's ID token carries one.</summary>
    public const string PictureHeader = "X-Test-Picture";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var sub = Request.Headers[SubHeader].ToString();
        if (string.IsNullOrEmpty(sub))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var claims = new List<Claim> { new("iss", Issuer), new("sub", sub) };
        var email = Request.Headers[EmailHeader].ToString();
        if (!string.IsNullOrEmpty(email))
        {
            claims.Add(new Claim("email", email));
        }

        var emailVerified = Request.Headers[EmailVerifiedHeader].ToString();
        if (!string.IsNullOrEmpty(emailVerified))
        {
            claims.Add(new Claim("email_verified", emailVerified));
        }

        var nonce = Request.Headers[NonceHeader].ToString();
        if (!string.IsNullOrEmpty(nonce))
        {
            claims.Add(new Claim("nonce", nonce));
        }

        var picture = Request.Headers[PictureHeader].ToString();
        if (!string.IsNullOrEmpty(picture))
        {
            claims.Add(new Claim("picture", picture));
        }

        var name = Request.Headers[NameHeader].ToString();
        if (!string.IsNullOrEmpty(name))
        {
            claims.Add(new Claim("name", name));
        }

        // The OIDC scheme's own authentication type, because this stands in for
        // it: credential-minting endpoints accept only a provider sign-in.
        var identity = new ClaimsIdentity(claims, authenticationType: Auth.AuthConstants.OidcAuthenticationType);
        var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(ticket));
    }
}
