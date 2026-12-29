using System.Collections.Immutable;
using Reeve.Domain.Alerts;

namespace Reeve.Application.Alerts;

public sealed record OpenAlert(OpenAlertRef Alert, bool IsActive, AlertState State);

public sealed class OpenAlertState(IEnumerable<OpenAlert> alerts, DateTimeOffset? nextSnoozeEndUtc, long loadStartedAt)
{
    private readonly ImmutableArray<OpenAlert> alerts = [.. alerts];

    public DateTimeOffset? NextSnoozeEndUtc => nextSnoozeEndUtc;

    public long LoadStartedAt => loadStartedAt;

    public IReadOnlyList<OpenAlertRef> Open(IReadOnlyCollection<string> kinds) =>
        [.. alerts.Where(alert => alert.State == AlertState.Open && kinds.Contains(alert.Alert.Kind)).Select(alert => alert.Alert)];

    public IReadOnlyList<OpenAlertRef> Active(string kind) =>
        [.. alerts.Where(alert => alert.IsActive && alert.Alert.Kind == kind).Select(alert => alert.Alert)];
}
