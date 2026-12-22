using Microsoft.Extensions.Logging;
using Reeve.Application.ReplicaStatus;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.BackendCluster.Singletons;

namespace Reeve.Infrastructure.HealthAlerts;

internal sealed class HealthAlertsGrain(
    HealthAlertPass checks, ReplicaStatusAlertReconciler replicaStatus, IApplicationClock clock, ILogger<HealthAlertsGrain> logger)
    : HomeSingletonGrain(clock, logger), IHealthAlertsGrain
{
    private long passes;

    protected override void Configure()
    {
        replicaStatus.ResetOwnership();
        Every("health alerts", HealthAlertPass.Period, cancellationToken => checks.RunAsync(passes++, cancellationToken));
    }
}
