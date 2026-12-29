using Reeve.Application.Alerts;
using Reeve.Domain.Alerts;

namespace Reeve.Tests.Shared;

internal static class AlertStates
{
    public static OpenAlertState Open(IEnumerable<OpenAlertRef> alerts, DateTimeOffset? nextSnoozeEndUtc = null) =>
        new(alerts.Select(alert => new OpenAlert(alert, true, AlertState.Open)), nextSnoozeEndUtc, 0);
}
