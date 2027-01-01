using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Cryptography;
using System.Text;
using Reeve.Application.Widgets;
using Reeve.Contracts;
using Reeve.Domain.Permissions;

namespace Reeve.Api.Controllers;

[ApiController]
[Route("api/widgets")]
public sealed class WidgetsController(
    IWidgetRepositoryService widgetService,
    IWidgetPreviewSessionService previewSessionService) : ReeveControllerBase
{
    [HttpGet("catalog")]
    [Authorize(Policy = PermissionCodes.WidgetsInstall)]
    [ProducesResponseType<IReadOnlyCollection<WidgetSummaryDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyCollection<WidgetSummaryDto>>> ListWidgets(
        [FromQuery] string? tag,
        [FromQuery] Guid? repoId,
        [FromQuery] string? trust,
        [FromQuery] string? search,
        CancellationToken cancellationToken)
    {
        var widgets = await widgetService.ListWidgetsAsync(tag, repoId, trust, search, cancellationToken);
        return Ok(widgets);
    }

    [HttpGet("updates")]
    [Authorize(Policy = PermissionCodes.WidgetsInstall)]
    [ProducesResponseType<IReadOnlyCollection<WidgetUpdateAvailableDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyCollection<WidgetUpdateAvailableDto>>> CheckForUpdates(CancellationToken cancellationToken)
    {
        var updates = await widgetService.CheckForUpdatesAsync(cancellationToken);
        return Ok(updates);
    }

    [HttpGet("{repoId:guid}/{widgetId}")]
    [Authorize(Policy = PermissionCodes.WidgetsInstall)]
    [ProducesResponseType<WidgetDetailsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<WidgetDetailsDto>> GetWidgetDetails(Guid repoId, string widgetId, CancellationToken cancellationToken)
    {
        try
        {
            var details = await widgetService.GetWidgetDetailsAsync(repoId, widgetId, cancellationToken);
            return Ok(details);
        }
        catch (WidgetRepositoryNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Repository not found"));
        }
        catch (WidgetNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Widget not found"));
        }
    }

    [HttpPost("{repoId:guid}/{widgetId}/install")]
    [Authorize(Policy = PermissionCodes.WidgetsInstall)]
    [ProducesResponseType<WidgetInstallationDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<WidgetInstallationDto>> InstallWidget(
        Guid repoId,
        string widgetId,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        try
        {
            var result = await widgetService.InstallWidgetAsync(userId, repoId, widgetId, cancellationToken);
            return Ok(result);
        }
        catch (WidgetRepositoryNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Repository not found"));
        }
        catch (WidgetNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Widget not found"));
        }
        catch (WidgetTamperedOrUnavailableException ex)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, ex.Message));
        }
    }

    [HttpDelete("installed/{installationId:guid}")]
    [Authorize(Policy = PermissionCodes.WidgetsInstall)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UninstallWidget(Guid installationId, CancellationToken cancellationToken = default)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        try
        {
            await widgetService.UninstallWidgetAsync(userId, installationId, cancellationToken);
            return NoContent();
        }
        catch (WidgetInstallationNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Installation not found"));
        }
    }

    [HttpGet("installed/{installationId:guid}/manifest")]
    [Authorize(Policy = AuthorizationPolicies.AccessToken)]
    [Produces("application/json")]
    public async Task<IActionResult> GetInstalledManifest(Guid installationId, CancellationToken cancellationToken = default)
    {
        try
        {
            return Content(await widgetService.GetInstalledManifestJsonAsync(installationId, cancellationToken), "application/json");
        }
        catch (WidgetInstallationNotFoundException)
        {
            return NotFound();
        }
    }

    [HttpGet("installed/{installationId:guid}/compatibility")]
    [Authorize(Policy = AuthorizationPolicies.AccessToken)]
    [ProducesResponseType<InstalledWidgetCompatibilityDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<InstalledWidgetCompatibilityDto>> GetInstalledCompatibility(Guid installationId, CancellationToken cancellationToken = default)
    {
        try
        {
            return Ok(await widgetService.GetInstalledCompatibilityAsync(installationId, cancellationToken));
        }
        catch (WidgetInstallationNotFoundException)
        {
            return NotFound();
        }
    }

    /// <summary>When <c>previewMode=true</c>, <paramref name="installationId"/> is actually a
    /// <c>WidgetPreviewSession</c> id serving cached bundle files (no installation row needed).</summary>
    [HttpGet("installed/{installationId:guid}/runtime.html")]
    [Authorize(Policy = AuthorizationPolicies.AccessToken)]
    [Produces("text/html")]
    public async Task<IActionResult> GetInstalledRuntime(
        Guid installationId,
        [FromQuery] bool previewMode = false,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        IReadOnlyCollection<string> bundleFiles;
        Func<string, CancellationToken, Task<InstalledWidgetFileContent?>> loadFile;

        if (previewMode)
        {
            var session = await previewSessionService.GetAsync(installationId, userId, cancellationToken);
            if (session == null)
                return NotFound();

            var cacheEntry = await widgetService.GetInstalledRuntimeFromCacheAsync(
                session.RepositoryId, session.WidgetId, cancellationToken);

            if (cacheEntry == null)
                return NotFound();

            bundleFiles = cacheEntry.BundleFiles;
            loadFile = (name, ct) => widgetService.GetCacheFileAsync(session.RepositoryId, session.WidgetId, name, ct);
        }
        else
        {
            InstalledWidgetRuntimeContent runtime;
            try
            {
                runtime = await widgetService.GetInstalledRuntimeAsync(installationId, cancellationToken);
            }
            catch (WidgetInstallationNotFoundException)
            {
                return NotFound();
            }

            bundleFiles = runtime.BundleFiles;
            loadFile = (name, ct) => widgetService.GetInstalledFileAsync(installationId, name, ct)!;
        }

        var scriptHashes = new List<string>();
        var scriptBuilder = new StringBuilder();
        foreach (var fileName in bundleFiles)
        {
            var file = await loadFile(fileName, cancellationToken);
            if (file == null)
                return NotFound();

            var source = Encoding.UTF8.GetString(file.Content);
            scriptHashes.Add(Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(source))));
            scriptBuilder.Append("    <script>").Append(source.Replace("</script", @"<\/script", StringComparison.OrdinalIgnoreCase)).Append("</script>\n");
        }

        var scriptsHtml = scriptBuilder.ToString();

        var html = $@"<!DOCTYPE html>
<html>
<head>
    <meta charset=""UTF-8"">
    <title>Widget Runtime</title>
    <style>
        body {{ margin: 0; padding: 0; overflow: hidden; background: transparent; }}
    </style>
</head>
<body>
    <div id=""root""></div>
    <script src=""/widget-sdk.js""></script>
{scriptsHtml}
</body>
</html>";

        var inlineHashes = string.Concat(scriptHashes.Select(h => $" 'sha256-{h}'"));
        Response.Headers.ContentSecurityPolicy =
            $"sandbox allow-scripts; default-src 'none'; script-src 'self'{inlineHashes}; style-src 'unsafe-inline'; connect-src 'self'";

        Response.Headers.XFrameOptions = "SAMEORIGIN";

        return Content(html, "text/html");
    }

    /// <summary>Serves a bundle file for a preview session; validates session ownership.
    /// No WidgetInstallation row is written — the file comes from the cached release.</summary>
    [HttpGet("preview/{sessionId:guid}/files/{*fileName}")]
    [Authorize(Policy = PermissionCodes.WidgetsInstall)]
    public async Task<IActionResult> GetPreviewFile(Guid sessionId, string fileName, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        var session = await previewSessionService.GetAsync(sessionId, userId, cancellationToken);
        if (session == null)
            return NotFound();

        var file = await widgetService.GetCacheFileAsync(session.RepositoryId, session.WidgetId, fileName, cancellationToken);
        if (file == null)
            return NotFound();

        return File(file.Content, file.ContentType);
    }

    [HttpGet("installed/{installationId:guid}/files/{*fileName}")]
    [Authorize(Policy = AuthorizationPolicies.AccessToken)]
    public async Task<IActionResult> GetInstalledFile(Guid installationId, string fileName, CancellationToken cancellationToken)
    {
        InstalledWidgetFileContent file;
        try
        {
            file = await widgetService.GetInstalledFileAsync(installationId, fileName, cancellationToken);
        }
        catch (WidgetInstallationNotFoundException)
        {
            return NotFound();
        }

        return File(file.Content, file.ContentType);
    }
}
