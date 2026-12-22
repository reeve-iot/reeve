using Reeve.Application.Alerts;

namespace Reeve.Infrastructure.HealthAlerts;

internal sealed class ClusterWorkloadAlertCheck(ClusterWorkloadAlertReconciler reconciler) : IHealthAlertCheck
{
    public string Name => "Workloads";

    public TimeSpan Every => TimeSpan.FromSeconds(30);

    public Task RunAsync(CancellationToken cancellationToken) => reconciler.ReconcileAsync(cancellationToken);
}

internal sealed class FailedWorkloadAlertCheck(FailedWorkloadAlerts alerts) : IHealthAlertCheck
{
    public string Name => "Failed workloads";

    public TimeSpan Every => TimeSpan.FromSeconds(30);

    public Task RunAsync(CancellationToken cancellationToken) => alerts.ReconcileAsync(cancellationToken);
}
