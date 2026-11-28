using System.Security.Claims;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;

namespace Reeve.Application.Alerts;

public sealed record AlertViewer(Guid UserId, IReadOnlySet<string> PermissionCodes, ClaimsPrincipal? Principal = null);

public sealed record AlertListQuery(
    AlertBox? Box = null,
    string? Kind = null,
    IssueSeverity? MinimumSeverity = null,
    AlertState? State = null,
    bool? NeedsAttention = null,
    bool? Suppressed = null,
    AlertSubjectType? SubjectType = null,
    Guid? SubjectId = null,
    Guid? PluginInstanceId = null,
    int Limit = 100,
    int Offset = 0,
    IssueSeverity? MaximumSeverity = null,
    AlertSuppressionMode? SuppressedBy = null,
    string? BoxId = null);

public sealed record AlertListItem(AlertRecord Alert, bool NeedsAttention, bool Suppressed, IReadOnlyList<AlertSuppression> Suppressions);

public sealed record AlertPage(IReadOnlyList<AlertListItem> Items, int Total, int AttentionCount, int CriticalCount);

public sealed record AlertKindSeverities(IssueSeverity WorstOpen, IssueSeverity? WorstNeedingAttention);

public interface IAlertQuery
{
    Task<AlertPage> ListAsync(AlertViewer viewer, AlertListQuery query, CancellationToken cancellationToken = default);

    Task<AlertPage> BubbleAsync(AlertViewer viewer, CancellationToken cancellationToken = default);

    Task<bool> DismissFromBubbleAsync(AlertViewer viewer, Guid alertId, CancellationToken cancellationToken = default);

    Task<IReadOnlyDictionary<string, int>> CountAttentionByKindAsync(AlertViewer viewer, CancellationToken cancellationToken = default);

    Task<IReadOnlyDictionary<string, AlertKindSeverities>> WorstSeverityByKindAsync(AlertViewer viewer, CancellationToken cancellationToken = default);

    Task<AlertListItem?> GetAsync(AlertViewer viewer, Guid alertId, CancellationToken cancellationToken = default);

    Task<IReadOnlySet<Guid>> DevicesInViewAsync(AlertViewer viewer, IReadOnlyCollection<Guid> deviceIds, CancellationToken cancellationToken = default);
}

public interface IAlertSignInStateStore
{
    Task RecordSignInAsync(Guid userId, DateTimeOffset signedInAtUtc, CancellationToken cancellationToken = default);
}

public interface IAlertAudience
{
    Task<IReadOnlyList<Guid>> UsersWhoMaySeeAsync(Guid alertId, CancellationToken cancellationToken = default);
}

public sealed record AlertChange(Guid AlertId, string Kind);

public interface IAlertChangeNotifier
{
    Task NotifyAsync(AlertChange change, CancellationToken cancellationToken = default);
}
