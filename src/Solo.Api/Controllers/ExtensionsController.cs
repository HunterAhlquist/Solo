using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Solo.Api.Auth;
using Solo.Data.Entities;
using Solo.Extensibility;
using Solo.Extensions;
using Solo.Shared.Dtos;

namespace Solo.Api.Controllers;

/// <summary>
/// Serves extension client assemblies and content, and the admin surface for
/// listing and uninstalling them.
/// </summary>
[Route("api/extensions")]
public sealed class ExtensionsController(
    ExtensionState state,
    ExtensionRegistry registry,
    ILogger<ExtensionsController> logger) : ApiControllerBase
{
    /// <summary>Lists enabled client extensions and their navigation entries.</summary>
    [HttpGet]
    public ActionResult<IReadOnlyList<ClientExtensionDto>> List() =>
        state.Enabled
            .Where(p => p.ClientAssembly is not null)
            .Select(p => new ClientExtensionDto(
                p.Id,
                p.Manifest.Name,
                p.Manifest.Version,
                p.Manifest.SoloClientVersion,
                Path.GetFileNameWithoutExtension(p.Manifest.Client),
                p.Manifest.Nav
                    .Select(n => new ClientExtensionNavDto(n.Route, n.Label, n.Icon, n.Requires.ToString()))
                    .ToList()))
            .ToList();

    /// <summary>Downloads an enabled extension's client assembly or dependency DLL.</summary>
    [HttpGet("{extensionId}/client/{fileName}")]
    public IActionResult GetClientAssembly(string extensionId, string fileName)
    {
        var package = state.Enabled.FirstOrDefault(p =>
            string.Equals(p.Id, extensionId, StringComparison.OrdinalIgnoreCase));
        if (package is null)
        {
            return NotFound();
        }

        var name = Path.GetFileNameWithoutExtension(fileName);
        var main = Path.GetFileNameWithoutExtension(package.Manifest.Client);

        byte[]? bytes = string.Equals(name, main, StringComparison.OrdinalIgnoreCase)
            ? package.ClientAssembly
            : package.ClientDependencies.GetValueOrDefault(name);

        return bytes is null ? NotFound() : File(bytes, "application/octet-stream");
    }

    /// <summary>Serves static assets from the package's <c>content/</c> folder.</summary>
    /// <remarks>Anonymous because browser subresource fetches (CSS/images) cannot send Authorization headers.</remarks>
    [HttpGet("{extensionId}/content/{**path}")]
    [AllowAnonymous]
    public IActionResult GetContent(string extensionId, string path)
    {
        var package = state.Enabled.FirstOrDefault(p =>
            string.Equals(p.Id, extensionId, StringComparison.OrdinalIgnoreCase));
        if (package is null || !package.Content.TryGetValue(path, out var content))
        {
            return NotFound();
        }

        Response.Headers.XContentTypeOptions = "nosniff";
        if (string.Equals(content.ContentType, "image/svg+xml", StringComparison.OrdinalIgnoreCase))
        {
            Response.Headers.ContentSecurityPolicy = SecurityHeaders.IsolationPolicy;
        }

        return File(content.Bytes, content.ContentType);
    }

    /// <summary>
    /// Everything the instance knows about extensions, including ones whose
    /// package is gone but whose data survives.
    /// </summary>
    [HttpGet("admin")]
    [Authorize(Policy = AuthConstants.SuperAdminPolicy)]
    public async Task<ActionResult<ExtensionAdminDto>> Admin(CancellationToken ct)
    {
        var rows = await registry.ListAsync(ct);
        var extensions = rows.Select(row =>
        {
            var package = state.Find(row.ExtensionId);
            var loadedThisBoot = package is not null;
            return new ExtensionRegistrationDto(
                row.ExtensionId,
                row.DisplayName,
                row.LastSeenVersion,
                row.SchemaName,
                row.State.ToString(),
                row.FailureReason,
                row.InstalledAt,
                row.LastLoadedAt,
                package?.Manifest.Hooks ?? [],
                // Purge only for something not loaded this boot: nothing in the
                // process is holding a DbContext against the schema, so the drop
                // needs no locking and no coordination.
                CanPurge: !loadedThisBoot);
        }).ToList();

        return new ExtensionAdminDto(
            extensions,
            state.Failures.Select(f => new ExtensionFailureDto(f.Source, f.Reason)).ToList());
    }

    /// <summary>Irreversibly drops an unloaded extension's schema and removes its keys from core field bags.</summary>
    [HttpDelete("{extensionId}/data")]
    [Authorize(Policy = AuthConstants.SuperAdminPolicy)]
    public async Task<IActionResult> Purge(
        string extensionId, PurgeExtensionRequest request, CancellationToken ct)
    {
        if (!string.Equals(request.ConfirmExtensionId, extensionId, StringComparison.Ordinal))
        {
            return Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Confirmation does not match",
                detail: "Type the extension's id exactly to confirm the purge.");
        }

        var rows = await registry.ListAsync(ct);
        var row = rows.FirstOrDefault(r =>
            string.Equals(r.ExtensionId, extensionId, StringComparison.OrdinalIgnoreCase));
        if (row is null)
        {
            return NotFound();
        }

        if (state.Find(extensionId) is not null)
        {
            return Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Extension is still installed",
                detail: "Remove the package from the extensions directory and restart the instance, " +
                        "then purge its data. Dropping a schema the running app still holds a " +
                        "connection to is not something this will do.");
        }

        logger.LogWarning(
            "Purging extension {Id} (schema {Schema}) at the request of {User}.",
            row.ExtensionId, row.SchemaName, User.Identity?.Name);

        await registry.PurgeAsync(row, ct);
        return NoContent();
    }
}
