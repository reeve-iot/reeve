using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Widgets;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Configuration;
using Microsoft.Extensions.Options;

namespace Reeve.Api.Controllers;

/// <summary>Widget gallery API: browse, detail, preview lifecycle, install, installed list, update-check.
/// Every endpoint requires widgets.install except the installed-widget choices, which dashboard editors read.</summary>
[ApiController]
[Route("api/widgets")]
public sealed class WidgetGalleryController(
    IWidgetGalleryService galleryService,
    IWidgetRepositoryService widgetService,
    IWidgetPreviewSessionService previewSessionService,
    IOptions<WidgetGalleryOptions> options) : ReeveControllerBase
{
    [HttpGet("gallery")]
    [Authorize(Policy = PermissionCodes.WidgetsInstall)]
    [ProducesResponseType<WidgetGalleryPageDto>(StatusCodes.Status200OK)]
    public async Task<ActionResult<WidgetGalleryPageDto>> ListGallery(
        [FromQuery] string? category,
        [FromQuery] Guid? repoId,
        [FromQuery] string? compatibility,
        [FromQuery] string? search,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 0,
        CancellationToken cancellationToken = default)
    {
        var effectivePageSize = pageSize > 0 ? pageSize : options.Value.GalleryPageSize;
        var filter = new WidgetGalleryFilterDto(category, repoId, compatibility, search, page, effectivePageSize);
        var result = await galleryService.ListAsync(filter, cancellationToken);

        return Ok(result);
    }

    [HttpGet("gallery/{repoId:guid}/{widgetId}")]
    [Authorize(Policy = PermissionCodes.WidgetsInstall)]
    [ProducesResponseType<WidgetGalleryDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<WidgetGalleryDetailDto>> GetDetail(
        Guid repoId,
        string widgetId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var detail = await galleryService.GetDetailAsync(repoId, widgetId, cancellationToken);
            return Ok(detail);
        }
        catch (WidgetNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Widget not found"));
        }
        catch (WidgetRepositoryNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Repository not found"));
        }
    }

    [HttpPost("gallery/{repoId:guid}/{widgetId}/preview")]
    [Authorize(Policy = PermissionCodes.WidgetsInstall)]
    [ProducesResponseType<WidgetPreviewSessionDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<WidgetPreviewSessionDto>> CreatePreviewSession(
        Guid repoId,
        string widgetId,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        var session = await previewSessionService.CreateAsync(userId, repoId, widgetId, cancellationToken);
        return Ok(session);
    }

    [HttpDelete("gallery/preview/{sessionId:guid}")]
    [Authorize(Policy = PermissionCodes.WidgetsInstall)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> EndPreviewSession(Guid sessionId, CancellationToken cancellationToken = default)
    {
        if (!TryGetCurrentUserId(out _))
            return Unauthorized();

        await previewSessionService.EndAsync(sessionId, cancellationToken);
        return NoContent();
    }

    /// <summary>Delegates to WidgetRepositoryService, which already emits the widget.installed audit
    /// event — do not duplicate it here.</summary>
    [HttpPost("gallery/{repoId:guid}/{widgetId}/install")]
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

    [HttpGet("installed")]
    [Authorize(Policy = PermissionCodes.WidgetsInstall)]
    [ProducesResponseType<IReadOnlyCollection<WidgetGalleryInstalledDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyCollection<WidgetGalleryInstalledDto>>> GetInstalled(
        CancellationToken cancellationToken = default)
    {
        var result = await galleryService.GetInstalledAsync(cancellationToken);
        return Ok(result);
    }

    [HttpGet("installed/choices")]
    [Authorize(Policy = PermissionCodes.DashboardsEdit)]
    [ProducesResponseType<IReadOnlyCollection<InstalledWidgetChoiceDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyCollection<InstalledWidgetChoiceDto>>> GetInstalledChoices(
        CancellationToken cancellationToken = default)
    {
        var result = await galleryService.GetInstalledChoicesAsync(cancellationToken);
        return Ok(result);
    }

    [HttpPost("installed/{installationId:guid}/update")]
    [Authorize(Policy = PermissionCodes.WidgetsInstall)]
    [ProducesResponseType<WidgetInstallationDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<WidgetInstallationDto>> UpdateInstalled(
        Guid installationId,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized();

        try
        {
            return Ok(await widgetService.UpdateWidgetAsync(userId, installationId, cancellationToken));
        }
        catch (WidgetInstallationNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Installation not found"));
        }
        catch (WidgetTamperedOrUnavailableException ex)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, ex.Message));
        }
    }

    [HttpPost("installed/{installationId:guid}/check-updates")]
    [Authorize(Policy = PermissionCodes.WidgetsInstall)]
    [ProducesResponseType<WidgetGalleryUpdateCheckDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<WidgetGalleryUpdateCheckDto>> CheckForUpdates(
        Guid installationId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await galleryService.CheckForUpdatesAsync(installationId, cancellationToken);
            return Ok(result);
        }
        catch (WidgetInstallationNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Installation not found"));
        }
    }
}
