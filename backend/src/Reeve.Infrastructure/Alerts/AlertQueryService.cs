using System.Linq.Expressions;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Reeve.Api.Contracts.Changes;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Contracts;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Changes;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.EntityFrameworkCore;
using IAuthorizationService = Reeve.Application.Authorization.IAuthorizationService;
using IPatScopeFilter = Reeve.Application.Authorization.IPatScopeFilter;

namespace Reeve.Infrastructure.Alerts;

public sealed class AlertQueryService(
    ReeveDbContext db, WorkflowDbContext workflowDb, IAuthorizationService authorization, IPatScopeFilter patScope, ISystemClock clock)
    : IAlertQuery, IAlertAudience
{
    private const int MaxLimit = 500;

    public async Task<AlertPage> ListAsync(AlertViewer viewer, AlertListQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(viewer);
        ArgumentNullException.ThrowIfNull(query);
        var now = clock.UtcNow;
        var matching = Filter(await VisibleAsync(viewer, cancellationToken), query, now);
        var (total, critical) = await CountTotalAndCriticalAsync(matching, cancellationToken);
        var attention = await matching.Where(NeedsAttention(now)).CountAsync(cancellationToken);
        var rows = await matching
            .OrderByDescending(row => row.Severity).ThenByDescending(row => row.ResolvedAtUtc ?? row.LastSeenAtUtc).ThenBy(row => row.Id)
            .Skip(Math.Max(0, query.Offset)).Take(Math.Clamp(query.Limit, 1, MaxLimit))
            .ToListAsync(cancellationToken);
        return new AlertPage(await ToItemsAsync(rows, now, cancellationToken), total, attention, critical);
    }

    private static async Task<(int Total, int Critical)> CountTotalAndCriticalAsync(IQueryable<AlertRow> matching, CancellationToken cancellationToken)
    {
        var bySeverity = await matching.GroupBy(row => row.Severity)
            .Select(group => new { Severity = group.Key, Count = group.Count() })
            .ToListAsync(cancellationToken);
        return (bySeverity.Sum(group => group.Count), bySeverity.Where(group => group.Severity == IssueSeverity.Critical).Sum(group => group.Count));
    }

    public async Task<IReadOnlyDictionary<string, int>> CountAttentionByKindAsync(AlertViewer viewer, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(viewer);
        var grouped = (await VisibleAsync(viewer, cancellationToken)).Where(NeedsAttention(clock.UtcNow))
            .GroupBy(alert => alert.Kind).Select(group => new { Kind = group.Key, Count = group.Count() });
        return (await grouped.ToListAsync(cancellationToken)).ToDictionary(group => group.Kind, group => group.Count, StringComparer.Ordinal);
    }

    public async Task<IReadOnlyDictionary<string, AlertKindSeverities>> WorstSeverityByKindAsync(AlertViewer viewer, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(viewer);
        var visible = await VisibleAsync(viewer, cancellationToken);
        var open = await visible.Where(alert => alert.State == AlertState.Open)
            .GroupBy(alert => alert.Kind).Select(group => new { Kind = group.Key, Worst = group.Max(alert => alert.Severity) })
            .ToListAsync(cancellationToken);
        var needing = await visible.Where(NeedsAttention(clock.UtcNow))
            .GroupBy(alert => alert.Kind).Select(group => new { Kind = group.Key, Worst = group.Max(alert => alert.Severity) })
            .ToDictionaryAsync(group => group.Kind, group => group.Worst, StringComparer.Ordinal, cancellationToken);
        return open.ToDictionary(group => group.Kind,
            group => new AlertKindSeverities(group.Worst, needing.TryGetValue(group.Kind, out var worst) ? worst : null), StringComparer.Ordinal);
    }

    public async Task<AlertPage> BubbleAsync(AlertViewer viewer, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(viewer);
        var previousSignIn = await db.AlertUserStates.AsNoTracking()
            .Where(state => state.UserId == viewer.UserId)
            .Select(state => state.PreviousSignInAtUtc)
            .SingleOrDefaultAsync(cancellationToken);
        var now = clock.UtcNow;
        var matching = (await VisibleAsync(viewer, cancellationToken)).Where(NeedsAttention(now));
        if (previousSignIn is { } previous) matching = matching.Where(alert => alert.AttentionSinceUtc > previous);
        matching = matching.Where(alert => !db.AlertUserDismissals.Any(dismissal =>
            dismissal.UserId == viewer.UserId && dismissal.AlertId == alert.Id && dismissal.AttentionEpoch == alert.AttentionEpoch));
        var (total, critical) = await CountTotalAndCriticalAsync(matching, cancellationToken);
        var rows = await matching.OrderByDescending(row => row.Severity).ThenByDescending(row => row.LastSeenAtUtc).ThenBy(row => row.Id)
            .Take(MaxLimit).ToListAsync(cancellationToken);
        var items = await ToItemsAsync(rows, now, cancellationToken);
        return new AlertPage(items, total, total, critical);
    }

    public async Task<bool> DismissFromBubbleAsync(AlertViewer viewer, Guid alertId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(viewer);
        var item = await GetAsync(viewer, alertId, cancellationToken);
        if (item is null) return false;
        await db.WritingAsync(ChangeSet.Of(new Change(ChangeKind.Alert, alertId)), () => db.Database.ExecuteSqlAsync($"""
            INSERT INTO core.alert_user_dismissals (user_id, alert_id, attention_epoch)
            VALUES ({viewer.UserId}, {alertId}, {item.Alert.AttentionEpoch})
            ON CONFLICT (user_id, alert_id, attention_epoch) DO NOTHING
            """, cancellationToken));
        return true;
    }

    public async Task<AlertListItem?> GetAsync(AlertViewer viewer, Guid alertId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(viewer);
        var row = await (await VisibleAsync(viewer, cancellationToken)).Where(alert => alert.Id == alertId).SingleOrDefaultAsync(cancellationToken);
        return row is null ? null : (await ToItemsAsync([row], clock.UtcNow, cancellationToken))[0];
    }

    public async Task<IReadOnlyList<Guid>> UsersWhoMaySeeAsync(Guid alertId, CancellationToken cancellationToken = default)
    {
        var kind = await db.AlertRows.AsNoTracking().Where(alert => alert.Id == alertId).Select(alert => alert.Kind).SingleOrDefaultAsync(cancellationToken);
        if (kind is null || !AlertKindCatalog.All.TryGetValue(kind, out var definition)) return [];
        var permission = definition.ViewPermission;
        var candidates = await db.Users.AsNoTracking()
            .Where(user => user.Status == UserStatus.Active && user.UserRoles.Any(userRole =>
                userRole.Role.RolePermissions.Any(rolePermission => rolePermission.Permission.Code == permission)))
            .Select(user => user.Id).ToListAsync(cancellationToken);
        var held = new HashSet<string>([permission], StringComparer.Ordinal);
        var audience = new List<Guid>();
        foreach (var userId in candidates)
        {
            if (await GetAsync(new AlertViewer(userId, held), alertId, cancellationToken) is not null) audience.Add(userId);
        }

        return audience;
    }

    private async Task<IQueryable<AlertRow>> VisibleAsync(AlertViewer viewer, CancellationToken cancellationToken)
    {
        var viewable = AlertKindCatalog.All.Values.Where(kind => AlertAccess.MayView(kind.Code, viewer.PermissionCodes)).ToList();
        var unscoped = viewable.Where(kind => kind.SubjectType is null).Select(kind => kind.Code).ToList();
        var deviceKinds = viewable.Where(kind => kind.SubjectType == AlertSubjectType.Device).Select(kind => kind.Code).ToList();
        var automationKinds = viewable.Where(kind => kind.SubjectType == AlertSubjectType.Automation).Select(kind => kind.Code).ToList();

        IQueryable<string> devices = deviceKinds.Count == 0
            ? db.LogicalDevices.AsNoTracking().Where(device => false).Select(device => device.Id.ToString())
            : (await GrantedDevicesAsync(viewer, cancellationToken)).Select(device => device.Id.ToString());
        var userId = viewer.UserId;
        IQueryable<string> automations = db.Automations.AsNoTracking().Where(automation => automation.CreatedByUserId == userId)
            .Select(automation => automation.Id.ToString());
        var automationPermissions = viewable.Where(kind => kind.SubjectType == AlertSubjectType.Automation).Select(kind => kind.ViewPermission).Distinct().ToList();
        IQueryable<string> ownedByEligibleCreator = db.Automations.AsNoTracking().Where(automation => db.Users.Any(user =>
                user.Id == automation.CreatedByUserId && user.Status == UserStatus.Active && user.UserRoles.Any(userRole =>
                    userRole.Role.RolePermissions.Any(rolePermission => automationPermissions.Contains(rolePermission.Permission.Code)))))
            .Select(automation => automation.Id.ToString());
        var outsidePatScope = await DevicesOutsidePatScopeAsync(viewer, deviceKinds, cancellationToken);
        var sceneKinds = viewable.Where(kind => kind.SubjectType == AlertSubjectType.Scene).ToList();
        var sceneKindCodes = sceneKinds.Select(kind => kind.Code).ToList();
        var visibleSceneAlerts = await SceneAlertFingerprintsAsync(viewer, sceneKinds, cancellationToken);
        var workflowKinds = viewable.Where(kind => kind.SubjectType == AlertSubjectType.Workflow).ToList();
        var workflowKindCodes = workflowKinds.Select(kind => kind.Code).ToList();
        var visibleWorkflowAlerts = await WorkflowAlertFingerprintsAsync(viewer, workflowKinds, cancellationToken);

        return db.AlertRows.AsNoTracking().Where(alert =>
            unscoped.Contains(alert.Kind)
            || (deviceKinds.Contains(alert.Kind) && alert.SubjectDeviceId != null && devices.Contains(alert.SubjectDeviceId)
                && !outsidePatScope.Contains(alert.SubjectDeviceId))
            || (automationKinds.Contains(alert.Kind) && alert.SubjectAutomationId != null && (automations.Contains(alert.SubjectAutomationId) || !ownedByEligibleCreator.Contains(alert.SubjectAutomationId)))
            || (sceneKindCodes.Contains(alert.Kind) && visibleSceneAlerts.Contains(alert.Fingerprint))
            || (workflowKindCodes.Contains(alert.Kind) && visibleWorkflowAlerts.Contains(alert.Fingerprint)));
    }

    private async Task<List<string>> SceneAlertFingerprintsAsync(AlertViewer viewer, List<AlertKindDefinition> sceneKinds, CancellationToken cancellationToken)
    {
        if (sceneKinds.Count == 0) return [];
        var sceneIds = await db.Scenes.AsNoTracking().Where(await authorization.GetAccessibleScenesFilterAsync(viewer.UserId, cancellationToken))
            .Select(scene => scene.Id).ToListAsync(cancellationToken);
        return sceneKinds.SelectMany(kind => sceneIds.Select(id => SubjectFingerprint(kind, id))).ToList();
    }

    private async Task<List<string>> WorkflowAlertFingerprintsAsync(AlertViewer viewer, List<AlertKindDefinition> workflowKinds, CancellationToken cancellationToken)
    {
        if (workflowKinds.Count == 0) return [];
        var codes = workflowKinds.Select(kind => kind.Code).ToList();
        var rows = await db.AlertRows.AsNoTracking().Where(alert => codes.Contains(alert.Kind))
            .Select(alert => new { alert.Kind, alert.Fingerprint, alert.ParametersJson }).ToListAsync(cancellationToken);
        if (rows.Count == 0) return [];
        var subjects = rows.Select(row => (row.Fingerprint, WorkflowId: SubjectIdOf(row.ParametersJson, AlertKindCatalog.All[row.Kind].SubjectAccessParameter!))).ToList();
        var workflowIds = subjects.Where(subject => subject.WorkflowId is not null).Select(subject => subject.WorkflowId!.Value).Distinct().ToList();
        var creators = await workflowDb.Workflows.AsNoTracking().Where(workflow => workflowIds.Contains(workflow.Id))
            .Select(workflow => new { workflow.Id, workflow.CreatedByUserId }).ToDictionaryAsync(workflow => workflow.Id, workflow => workflow.CreatedByUserId, cancellationToken);
        var creatorIds = creators.Values.Distinct().ToList();
        var permissions = workflowKinds.Select(kind => kind.ViewPermission).Distinct().ToList();
        var eligibleCreators = (await db.Users.AsNoTracking().Where(user => creatorIds.Contains(user.Id) && user.Status == UserStatus.Active
                && user.UserRoles.Any(userRole => userRole.Role.RolePermissions.Any(rolePermission => permissions.Contains(rolePermission.Permission.Code))))
            .Select(user => user.Id).ToListAsync(cancellationToken)).ToHashSet();
        return subjects.Where(subject => subject.WorkflowId is not { } id || !creators.TryGetValue(id, out var creator)
                || !eligibleCreators.Contains(creator) || creator == viewer.UserId)
            .Select(subject => subject.Fingerprint).ToList();
    }

    private static Guid? SubjectIdOf(string parametersJson, string parameter)
    {
        using var parameters = JsonDocument.Parse(parametersJson);
        return parameters.RootElement.ValueKind == JsonValueKind.Object && parameters.RootElement.TryGetProperty(parameter, out var value)
            && value.ValueKind == JsonValueKind.String && Guid.TryParse(value.GetString(), out var id) ? id : null;
    }

    private static string SubjectFingerprint(AlertKindDefinition kind, Guid subjectId) =>
        AlertFingerprint.Create(kind, new Dictionary<string, string?> { [kind.SubjectAccessParameter!] = subjectId.ToString("D") }).Hash;

    private async Task<List<string>> DevicesOutsidePatScopeAsync(AlertViewer viewer, List<string> deviceKinds, CancellationToken cancellationToken)
    {
        if (!IsTokenScoped(viewer) || deviceKinds.Count == 0) return [];
        var subjects = await db.AlertRows.AsNoTracking().Where(alert => deviceKinds.Contains(alert.Kind) && alert.SubjectDeviceId != null)
            .Select(alert => alert.SubjectDeviceId!).Distinct().ToListAsync(cancellationToken);
        var ids = subjects.Select(subject => Guid.TryParse(subject, out var id) ? id : (Guid?)null).Where(id => id.HasValue).Select(id => id!.Value).ToList();
        var allowed = await WithinTokenScopeAsync(viewer, ids, cancellationToken);
        return subjects.Where(subject => !Guid.TryParse(subject, out var id) || !allowed.Contains(id)).ToList();
    }

    public async Task<IReadOnlySet<Guid>> DevicesInViewAsync(AlertViewer viewer, IReadOnlyCollection<Guid> deviceIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(viewer);
        var mayViewDeviceAlerts = AlertKindCatalog.All.Values.Any(kind =>
            kind.SubjectType == AlertSubjectType.Device && AlertAccess.MayView(kind.Code, viewer.PermissionCodes));
        if (deviceIds.Count == 0 || !mayViewDeviceAlerts) return new HashSet<Guid>();
        var wanted = deviceIds.Distinct().ToList();
        var granted = await (await GrantedDevicesAsync(viewer, cancellationToken)).Where(device => wanted.Contains(device.Id))
            .Select(device => device.Id).ToListAsync(cancellationToken);
        return await WithinTokenScopeAsync(viewer, granted, cancellationToken);
    }

    private async Task<IQueryable<LogicalDevice>> GrantedDevicesAsync(AlertViewer viewer, CancellationToken cancellationToken) =>
        db.LogicalDevices.AsNoTracking().Where(await authorization.GetAccessibleDevicesFilterAsync(viewer.UserId, cancellationToken));

    private static bool IsTokenScoped(AlertViewer viewer) =>
        !string.IsNullOrWhiteSpace(viewer.Principal?.FindFirst(PatScopeClaims.ScopeJsonClaim)?.Value);

    private async Task<IReadOnlySet<Guid>> WithinTokenScopeAsync(AlertViewer viewer, IReadOnlyCollection<Guid> deviceIds, CancellationToken cancellationToken) =>
        IsTokenScoped(viewer) ? await patScope.FilterAllowedDevicesAsync(viewer.Principal!, deviceIds, cancellationToken) : deviceIds.ToHashSet();

    private IQueryable<AlertRow> Filter(IQueryable<AlertRow> alerts, AlertListQuery query, DateTimeOffset now)
    {
        if (query.Box is { } box)
        {
            var kinds = AlertKindCatalog.All.Values.Where(kind => kind.Box == box).Select(kind => kind.Code).ToList();
            alerts = alerts.Where(alert => kinds.Contains(alert.Kind));
        }

        if (query.BoxId is { } boxId)
        {
            var hosted = StatusBoxCatalog.KindsOf(boxId).Select(kind => kind.Code).ToList();
            alerts = alerts.Where(alert => hosted.Contains(alert.Kind));
        }

        if (query.Kind is { } code) alerts = alerts.Where(alert => alert.Kind == code);
        if (query.MinimumSeverity is { } severity) alerts = alerts.Where(alert => alert.Severity >= severity);
        if (query.MaximumSeverity is { } ceiling) alerts = alerts.Where(alert => alert.Severity <= ceiling);
        if (query.SuppressedBy is { } mode) alerts = alerts.Where(SuppressedBy(mode, now));
        if (query.State is { } state) alerts = alerts.Where(alert => alert.State == state);
        if (query.PluginInstanceId is { } instance) alerts = alerts.Where(alert => alert.PluginInstanceId == instance);
        if (query.NeedsAttention is { } attention)
            alerts = attention ? alerts.Where(NeedsAttention(now)) : alerts.Where(NeedsAttention(now).Not());
        if (query.Suppressed is { } suppressed)
            alerts = suppressed ? alerts.Where(Suppressed(now)) : alerts.Where(Suppressed(now).Not());
        return FilterBySubject(alerts, query);
    }

    private static IQueryable<AlertRow> FilterBySubject(IQueryable<AlertRow> alerts, AlertListQuery query)
    {
        return query.SubjectType switch
        {
            AlertSubjectType.Device when query.SubjectId is { } id => Subject(alerts, id, device: true),
            AlertSubjectType.Device => alerts.Where(alert => alert.SubjectDeviceId != null),
            AlertSubjectType.Automation when query.SubjectId is { } id => Subject(alerts, id, device: false),
            AlertSubjectType.Automation => alerts.Where(alert => alert.SubjectAutomationId != null),
            AlertSubjectType.Scene or AlertSubjectType.Workflow => FingerprintSubject(alerts, query.SubjectType.Value, query.SubjectId),
            _ => alerts
        };
    }

    private static IQueryable<AlertRow> FingerprintSubject(IQueryable<AlertRow> alerts, AlertSubjectType subjectType, Guid? subjectId)
    {
        var kinds = AlertKindCatalog.All.Values.Where(kind => kind.SubjectType == subjectType).ToList();
        if (subjectId is not { } id)
        {
            var codes = kinds.Select(kind => kind.Code).ToList();
            return alerts.Where(alert => codes.Contains(alert.Kind));
        }

        var fingerprints = kinds.Select(kind => SubjectFingerprint(kind, id)).ToList();
        return alerts.Where(alert => fingerprints.Contains(alert.Fingerprint));
    }

    private static IQueryable<AlertRow> Subject(IQueryable<AlertRow> alerts, Guid id, bool device)
    {
        var text = id.ToString("D");
        return device ? alerts.Where(alert => alert.SubjectDeviceId == text) : alerts.Where(alert => alert.SubjectAutomationId == text);
    }

    private Expression<Func<AlertRow, bool>> NeedsAttention(DateTimeOffset now) =>
        ((Expression<Func<AlertRow, bool>>)(alert =>
            alert.Severity >= IssueSeverity.Warning && alert.State == AlertState.Open
            && !(alert.AcknowledgedOccurrence == alert.Occurrence && alert.AcknowledgedSeverity != null && alert.Severity <= alert.AcknowledgedSeverity)))
        .AndAlso(Covered(now).Not());

    private Expression<Func<AlertRow, bool>> Suppressed(DateTimeOffset now) => Covered(now);

    private Expression<Func<AlertRow, bool>> SuppressedBy(AlertSuppressionMode mode, DateTimeOffset now) => Covered(now, mode);

    private Expression<Func<AlertRow, bool>> Covered(DateTimeOffset now, AlertSuppressionMode? mode = null) => alert =>
        db.AlertSuppressions.Any(suppression => suppression.Fingerprint == alert.Fingerprint && (mode == null || suppression.Mode == mode)
            && alert.Severity <= suppression.Severity && (suppression.Mode == AlertSuppressionMode.Silenced || suppression.UntilUtc > now));

    private async Task<IReadOnlyList<AlertListItem>> ToItemsAsync(List<AlertRow> rows, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var fingerprints = rows.Select(row => row.Fingerprint).ToList();
        var suppressions = (await db.AlertSuppressions.AsNoTracking().Where(suppression => fingerprints.Contains(suppression.Fingerprint)).ToListAsync(cancellationToken))
            .Select(suppression => suppression.ToRecord()).ToLookup(suppression => suppression.Fingerprint, StringComparer.Ordinal);
        return rows.Select(row =>
        {
            var record = row.ToRecord();
            var own = suppressions[row.Fingerprint].ToList();
            return new AlertListItem(record, AlertRules.NeedsAttention(record, own, now),
                own.Any(s => AlertSuppression.Covers(s.Severity, s.Mode, s.UntilUtc, record.Severity, now)), own);
        }).ToList();
    }
}

internal static class ExpressionNegation
{
    public static Expression<Func<T, bool>> Not<T>(this Expression<Func<T, bool>> predicate) =>
        Expression.Lambda<Func<T, bool>>(Expression.Not(predicate.Body), predicate.Parameters);

    public static Expression<Func<T, bool>> AndAlso<T>(this Expression<Func<T, bool>> left, Expression<Func<T, bool>> right)
    {
        var parameter = left.Parameters[0];
        var rebound = new Rebinder(right.Parameters[0], parameter).Visit(right.Body);
        return Expression.Lambda<Func<T, bool>>(Expression.AndAlso(left.Body, rebound), parameter);
    }

    private sealed class Rebinder(ParameterExpression from, ParameterExpression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : base.VisitParameter(node);
    }
}
