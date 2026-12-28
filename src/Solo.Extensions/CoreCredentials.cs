using System.Security.Claims;

namespace Solo.Extensions;

/// <summary>
/// The two credentials core trusts or issues itself, named by the authentication
/// type core's handlers give them: a provider sign-in, and a Solo session.
/// </summary>
/// <remarks>
/// <para>The names belong to <c>Solo.Api.Auth.AuthConstants</c>, which this
/// assembly can't reference, so they are repeated here and a test holds the two
/// together, as it does the policy names in <c>SoloPolicies</c>.</para>
///
/// <para>An allowlist, as core's own credential rules are: what is admitted is
/// the person's own sign-in, and every lesser credential issued on its behalf —
/// a page's hosted session, background work, an extension's token — is refused
/// without having to be named, including any core adds later.</para>
/// </remarks>
public static class CoreCredentials
{
    public const string ProviderSignIn = "SoloOidc";
    public const string Session = "SoloSession";

    public static bool IsPersonsOwn(ClaimsPrincipal user) =>
        user.Identity?.AuthenticationType is ProviderSignIn or Session;
}
