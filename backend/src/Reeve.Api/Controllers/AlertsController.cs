using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Auditing;
using Reeve.Application.Alerts;
using ApplicationAuditEntry = Reeve.Application.Auditing.AuditEntry;
using Reeve.Contracts;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Alerts.Delivery;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.RuntimeSettings;
using Reeve.PluginAbstractions;

namespace Reeve.Api.Controllers;

/// <summary>Alerts as the caller may see them. Which alerts exist for a caller, and which actions they may take, is
/// decided per kind by <see cref="AlertAccess"/> and per subject by the store query, never by this controller.</summary>
[ApiController]
[Route("api/alerts")]
[Authorize(Policy = AuthorizationPolicies.AccessToken)]
[ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
public sealed class AlertsController(
    IAlertQuery query,
    AlertActionService actions,
    ReeveDbContext db,
    IRuntimeSettingsStore runtimeSettings,
    IPluginInstanceManager plugins,
    IAuditWriter auditWriter) : ReeveControllerBase
{
    private const string InvalidAccessTokenMessage = "Invalid access token.";

    private const int MaxLimit = 500;

    [HttpGet("delivery")]
    [ProducesResponseType<AlertDeliveryResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<AlertDeliveryResponse>> GetDelivery(CancellationToken cancellationToken)
    {
        if (!TryDeliveryViewer(out _, out var denied)) return denied!;
        var settings = await AlertDeliverySettings.ReadAsync(db, cancellationToken);
        return Ok(await BuildDeliveryResponseAsync(settings, cancellationToken));
    }

    [HttpPut("delivery")]
    [ProducesResponseType<AlertDeliveryResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<AlertDeliveryResponse>> PutDelivery(
        [FromBody] AlertDeliverySettingsDto request, CancellationToken cancellationToken)
    {
        if (!TryDeliveryViewer(out var userId, out var denied)) return denied!;
        if (!AlertDeliverySettings.TryParseSeverity(request.MinSeverity, out var severity))
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "minSeverity must be Warning, Error or Critical."));
        if (request.SinkInstanceIds is null || request.SinkInstanceIds.Count > 20 ||
            request.SinkInstanceIds.Distinct().Count() != request.SinkInstanceIds.Count)
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "sinkInstanceIds must contain at most 20 unique ids."));

        var liveSinks = plugins.GetOutputPlugins().Where(pair => PluginCapabilities.Has<INotificationSink>(pair.Plugin)).Select(pair => pair.InstanceId).ToHashSet();
        var current = await AlertDeliverySettings.ReadAsync(db, cancellationToken);
        var existing = await AlertDeliverySinks.ExistingAsync(db, request.SinkInstanceIds, cancellationToken);
        var kept = request.SinkInstanceIds.Where(id => existing.Contains(id)).ToArray();
        if (request.SinkInstanceIds.Any(id => !existing.Contains(id) && !current.SinkInstanceIds.Contains(id)) ||
            kept.Any(id => !liveSinks.Contains(id) && !current.SinkInstanceIds.Contains(id)))
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "Every sink must be a notification sink instance."));

        var settings = new AlertDeliverySettings(severity, kept);
        try { settings.Validate(); }
        catch (ArgumentException exception)
        {
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, exception.Message));
        }
        await settings.WriteAsync(runtimeSettings, cancellationToken);
        await auditWriter.WriteAsync(new ApplicationAuditEntry(userId, "alerts.delivery_changed", "AlertDelivery", null,
            new { minSeverity = severity.ToString(), sinkInstanceIds = settings.SinkInstanceIds }), cancellationToken);
        return Ok(await BuildDeliveryResponseAsync(settings, cancellationToken));
    }

    private bool TryDeliveryViewer(out Guid userId, out ObjectResult? denied)
    {
        denied = null;
        if (!TryGetCurrentUserId(out userId))
        {
            denied = Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
            return false;
        }
        var permissions = User.FindAll(AuthenticationConstants.PermissionsClaim).Select(claim => claim.Value)
            .ToHashSet(StringComparer.Ordinal);
        if (permissions.Contains(PermissionCodes.HomeManage)) return true;
        denied = ForbiddenFromPermission(new UnauthorizedAccessException("alert delivery requires home.manage"));
        return false;
    }

    private async Task<AlertDeliveryResponse> BuildDeliveryResponseAsync(AlertDeliverySettings settings, CancellationToken ct)
    {
        var selectedIds = settings.SinkInstanceIds.ToHashSet();
        var loaded = plugins.GetOutputPlugins().Where(pair => PluginCapabilities.Has<INotificationSink>(pair.Plugin)).Select(pair => pair.InstanceId).ToHashSet();
        var instances = await db.PluginInstances.AsNoTracking()
            .Where(instance => selectedIds.Contains(instance.Id) || loaded.Contains(instance.Id))
            .OrderBy(instance => instance.DisplayName)
            .ToListAsync(ct);
        var sinks = instances.Select(instance => new AlertDeliverySinkDto(instance.Id, instance.DisplayName, loaded.Contains(instance.Id), false))
            .Concat(selectedIds.Except(instances.Select(instance => instance.Id))
                .Select(id => new AlertDeliverySinkDto(id, id.ToString("D"), false, true)))
            .ToArray();
        var lastFailure = await db.AlertDeliveryOutbox.AsNoTracking()
            .Where(row => row.State == "Failed" && row.CompletedAtUtc != null)
            .MaxAsync(row => row.CompletedAtUtc, ct);
        return new AlertDeliveryResponse(new AlertDeliverySettingsDto(settings.MinSeverity.ToString(), settings.SinkInstanceIds), sinks, lastFailure);
    }

    [HttpGet]
    [ProducesResponseType<AlertListResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<AlertListResponse>> List(
        [FromQuery] AlertBox? box, [FromQuery] string? kind, [FromQuery] IssueSeverity? minSeverity, [FromQuery] AlertState? state,
        [FromQuery] bool? needsAttention, [FromQuery] bool? suppressed, [FromQuery] AlertSubjectType? subjectType, [FromQuery] Guid? subjectId,
        [FromQuery] Guid? pluginInstanceId, CancellationToken cancellationToken, [FromQuery] int limit = 100, [FromQuery] int offset = 0,
        [FromQuery] IssueSeverity? maxSeverity = null, [FromQuery] AlertSuppressionMode? suppression = null, [FromQuery] string? boxId = null)
    {
        if (!TryViewer(out var viewer)) return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        if (limit is < 1 or > MaxLimit) return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, $"limit must be between 1 and {MaxLimit}."));
        if (offset < 0) return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "offset must not be negative."));
        if (subjectId is not null && subjectType is null) return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "subjectId needs subjectType."));
        if (!IsDefined(box) || !IsDefined(minSeverity) || !IsDefined(maxSeverity) || !IsDefined(state) || !IsDefined(subjectType) || !IsDefined(suppression)
            || (boxId is not null && !StatusBoxCatalog.IsKnown(boxId)))
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "A filter value is not recognised."));
        if (minSeverity is { } floor && maxSeverity is { } ceiling && floor > ceiling)
            return BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "minSeverity must not be above maxSeverity."));

        var page = await query.ListAsync(viewer, new AlertListQuery(box, kind, minSeverity, state, needsAttention, suppressed, subjectType,
            subjectId, pluginInstanceId, limit, offset, maxSeverity, suppression, boxId), cancellationToken);
        return Ok(new AlertListResponse(page.Items.Select(item => AlertMapper.ToDto(item, viewer, plugins)).ToArray(), page.Total, page.AttentionCount, page.CriticalCount));
    }

    [HttpGet("bubble")]
    [ProducesResponseType<AlertListResponse>(StatusCodes.Status200OK)]
    public async Task<ActionResult<AlertListResponse>> Bubble(CancellationToken cancellationToken)
    {
        if (!TryViewer(out var viewer)) return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        var page = await query.BubbleAsync(viewer, cancellationToken);
        return Ok(new AlertListResponse(page.Items.Select(item => AlertMapper.ToDto(item, viewer, plugins)).ToArray(), page.Total, page.AttentionCount, page.CriticalCount));
    }

    [HttpPost("{id:guid}/bubble-dismiss")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DismissFromBubble(Guid id, CancellationToken cancellationToken)
    {
        if (!TryViewer(out var viewer)) return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        return await query.DismissFromBubbleAsync(viewer, id, cancellationToken)
            ? NoContent()
            : NotFound(CreateProblem(StatusCodes.Status404NotFound, "Alert not found."));
    }

    [HttpPost("{id:guid}/acknowledge")]
    [ProducesResponseType<AlertDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public Task<IActionResult> Acknowledge(Guid id, CancellationToken cancellationToken) =>
        ActAsync(id, (viewer, ct) => actions.AcknowledgeAsync(viewer, id, ct), cancellationToken);

    [HttpPost("{id:guid}/snooze")]
    [ProducesResponseType<AlertDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public Task<IActionResult> Snooze(Guid id, [FromBody] AlertSnoozeRequest request, CancellationToken cancellationToken)
    {
        AlertSnoozeDuration? duration = request.Duration switch
        {
            "1h" => AlertSnoozeDuration.OneHour,
            "1d" => AlertSnoozeDuration.OneDay,
            "7d" => AlertSnoozeDuration.SevenDays,
            _ => null
        };
        if (duration is not { } chosen)
            return Task.FromResult<IActionResult>(BadRequest(CreateProblem(StatusCodes.Status400BadRequest, "duration must be 1h, 1d or 7d.")));
        return ActAsync(id, (viewer, ct) => actions.SnoozeAsync(viewer, id, chosen, request.Note, ct), cancellationToken);
    }

    [HttpPost("{id:guid}/silence")]
    [ProducesResponseType<AlertDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public Task<IActionResult> Silence(Guid id, [FromBody] AlertSilenceRequest? request, CancellationToken cancellationToken) =>
        ActAsync(id, (viewer, ct) => actions.SilenceAsync(viewer, id, request?.Note, ct), cancellationToken);

    [HttpDelete("{id:guid}/snooze")]
    [ProducesResponseType<AlertDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public Task<IActionResult> Unsnooze(Guid id, CancellationToken cancellationToken) =>
        ActAsync(id, (viewer, ct) => actions.UnsnoozeAsync(viewer, id, ct), cancellationToken);

    [HttpDelete("{id:guid}/silence")]
    [ProducesResponseType<AlertDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public Task<IActionResult> Unsilence(Guid id, CancellationToken cancellationToken) =>
        ActAsync(id, (viewer, ct) => actions.UnsilenceAsync(viewer, id, ct), cancellationToken);

    private async Task<IActionResult> ActAsync(Guid id, Func<AlertViewer, CancellationToken, Task<AlertActionStatus>> act, CancellationToken cancellationToken)
    {
        if (!TryViewer(out var viewer)) return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, InvalidAccessTokenMessage));
        switch (await act(viewer, cancellationToken))
        {
            case AlertActionStatus.NotFound:
                return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Alert not found."));
            case AlertActionStatus.Forbidden:
                return ForbiddenFromPermission(new UnauthorizedAccessException($"alert {id}: the act permission of its kind is missing"));
            case AlertActionStatus.NothingToRemove:
                return Conflict(CreateProblem(StatusCodes.Status409Conflict, "The alert has no such snooze or silence."));
        }

        var item = await query.GetAsync(viewer, id, cancellationToken);
        return item is null ? NoContent() : Ok(AlertMapper.ToDto(item, viewer, plugins));
    }

    private bool TryViewer(out AlertViewer viewer)
    {
        viewer = null!;
        if (!TryGetCurrentUserId(out var userId)) return false;
        viewer = new AlertViewer(userId,
            User.FindAll(AuthenticationConstants.PermissionsClaim).Select(claim => claim.Value).ToHashSet(StringComparer.Ordinal), User);
        return true;
    }

    private static bool IsDefined<T>(T? value) where T : struct, Enum => value is null || Enum.IsDefined(value.Value);
}

internal static class AlertMapper
{
    public static AlertDto ToDto(AlertListItem item, AlertViewer viewer, IPluginInstanceManager plugins)
    {
        var alert = item.Alert;
        var kind = AlertKindCatalog.All[alert.Kind];
        return new AlertDto(alert.Id, alert.Kind, kind.Box.ToString(), kind.Lifecycle.ToString(), alert.Severity.ToString(), alert.State.ToString(),
            alert.Active, alert.Payload.Message, alert.Payload.FixHint, RepairOffered(alert, plugins), kind.DocumentationPath, alert.Payload.DocsUrl,
            AlertRoutes.ResolveFixRoute(kind, alert.Parameters), alert.Parameters, alert.PluginInstanceId, alert.Occurrence, alert.OccurrenceCount,
            alert.FirstSeenAtUtc, alert.LastSeenAtUtc, alert.ResolvedAtUtc, alert.AttentionEpoch, alert.AttentionSinceUtc, item.NeedsAttention,
            item.Suppressed, AlertRules.AcknowledgementCovers(alert), alert.AcknowledgedBy, alert.AcknowledgedAtUtc,
            item.Suppressions.Select(s => new AlertSuppressionDto(s.Mode.ToString(), s.Severity.ToString(), s.UntilUtc, s.SetAtUtc, s.SetBy, s.Note)).ToArray(),
            AlertAccess.MayAct(alert.Kind, viewer.PermissionCodes), alert.Payload.MetadataJson);
    }

    private static string? RepairOffered(AlertRecord alert, IPluginInstanceManager plugins) =>
        alert.PluginInstanceId is { } instanceId && plugins.IsSupervised(instanceId) ? null : alert.Payload.RepairFlowId;
}
