using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Solo.Api.Auth;
using Solo.Api.Updates;
using Solo.Shared.Dtos;

namespace Solo.Api.Controllers;

/// <summary>Reports available server/extension updates and installs extension updates (super admin only).</summary>
[Route("api/updates")]
[Authorize(Policy = AuthConstants.SuperAdminPolicy)]
public sealed class UpdatesController(
    UpdateChecker checker,
    ExtensionUpdateInstaller installer,
    UpdateActivity activity,
    IHostApplicationLifetime lifetime,
    ILogger<UpdatesController> logger) : ApiControllerBase
{
    /// <summary>Returns cached server and extension update status; pass <c>refresh=true</c> to re-read feeds.</summary>
    [HttpGet]
    public async Task<ActionResult<UpdateStatusDto>> Get(
        [FromQuery] bool refresh, CancellationToken ct) =>
        await checker.GetStatusAsync(refresh, ct);

    /// <summary>Installs an extension update and stops the host after the response is sent so a supervisor restarts it.</summary>
    [HttpPost("extensions/{extensionId}")]
    public async Task<ActionResult<ExtensionUpdateResultDto>> UpdateExtension(
        string extensionId, UpdateExtensionRequest request)
    {
        if (!string.Equals(request.ConfirmExtensionId, extensionId, StringComparison.Ordinal))
        {
            return Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Confirmation does not match",
                detail: "Type the extension's id exactly to confirm the update.");
        }

        // Stripped of line breaks before it is logged: it is the raw route
        // value, and nothing has yet checked it names an installed extension.
        var loggedId = extensionId.ReplaceLineEndings(string.Empty);
        logger.LogWarning(
            "Extension {Id} update requested by {User}.", loggedId, User.Identity?.Name);

        activity.Begin();
        var restarting = false;
        try
        {
            var outcome = await installer.InstallAsync(extensionId, lifetime.ApplicationStopping);
            if (!outcome.Found)
            {
                return NotFound();
            }

            if (outcome.Error is not null)
            {
                return Problem(
                    statusCode: StatusCodes.Status409Conflict,
                    title: "Update not applied",
                    detail: outcome.Error);
            }

            restarting = true;
            RestartAfterResponse($"extension {loggedId} {outcome.Version}");
            return new ExtensionUpdateResultDto(extensionId, outcome.Version!, Restarting: true);
        }
        finally
        {
            if (!restarting)
            {
                activity.End();
            }
        }
    }

    /// <summary>Installs the named extension updates and restarts once if any succeeded.</summary>
    /// <remarks>Ignores request abort so partially installed packages are not left waiting for a later restart.</remarks>
    [HttpPost("extensions")]
    public async Task<ActionResult<ExtensionBulkUpdateResultDto>> UpdateExtensions(
        UpdateExtensionsRequest request)
    {
        var ids = request.ExtensionIds.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (ids.Count == 0)
        {
            return Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Nothing to update",
                detail: "Name at least one extension to update.");
        }

        logger.LogWarning(
            "Update of {Count} extensions requested by {User}.", ids.Count, User.Identity?.Name);

        activity.Begin();
        var installed = new List<ExtensionUpdateResultDto>();
        var failed = new List<ExtensionUpdateFailureDto>();
        try
        {
            foreach (var id in ids)
            {
                var outcome = await installer.InstallAsync(id, lifetime.ApplicationStopping);
                if (!outcome.Found)
                {
                    failed.Add(new ExtensionUpdateFailureDto(id, "It is not installed on this instance."));
                }
                else if (outcome.Error is not null)
                {
                    failed.Add(new ExtensionUpdateFailureDto(id, outcome.Error));
                }
                else
                {
                    installed.Add(new ExtensionUpdateResultDto(id, outcome.Version!, Restarting: true));
                }
            }
        }
        finally
        {
            // Whatever is on disk by now is loaded only by a restart, even if
            // something below threw on the way to the next one.
            if (installed.Count > 0)
            {
                RestartAfterResponse($"{installed.Count} updated extensions");
            }
            else
            {
                activity.End();
            }
        }

        return new ExtensionBulkUpdateResultDto(installed, failed, Restarting: installed.Count > 0);
    }

    /// <summary>
    /// Stops the host once the response has gone out. See
    /// <see cref="UpdateExtension"/> for why it waits for that.
    /// </summary>
    private void RestartAfterResponse(string loading) =>
        Response.OnCompleted(() =>
        {
            logger.LogWarning("Restarting to load {Loading}.", loading);
            lifetime.StopApplication();
            return Task.CompletedTask;
        });
}
