using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Solo.AI.Controllers;

/// <summary>
/// Refuses every credential that isn't somebody's own sign-in: an MCP token, a background grant, and the
/// stand-in an app gives a page it hosts.
/// </summary>
/// <remarks>
/// The two that are left are named by the authentication type core gives them, which the contract doesn't
/// carry. A kind core adds later is refused until it is named here.
/// </remarks>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class SignedInOnlyAttribute : Attribute, IAuthorizationFilter
{
    public void OnAuthorization(AuthorizationFilterContext context)
    {
        if (context.HttpContext.User.Identity?.AuthenticationType is not ("SoloOidc" or "SoloSession"))
        {
            context.Result = new ObjectResult(new ProblemDetails
            {
                Status = StatusCodes.Status403Forbidden, Title = "Not with a token",
                Detail = "Sign in to Solo to set up the Assistant.",
            }) { StatusCode = StatusCodes.Status403Forbidden };
        }
    }
}
