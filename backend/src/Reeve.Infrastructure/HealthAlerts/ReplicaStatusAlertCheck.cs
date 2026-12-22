using Reeve.Application.ReplicaStatus;

namespace Reeve.Infrastructure.HealthAlerts;

internal sealed class ReplicaStatusAlertCheck(ReplicaStatusAlertReconciler reconciler) : IHealthAlertCheck
{
    public string Name => "Replica status";

    public TimeSpan Every => TimeSpan.FromSeconds(30);

    public Task RunAsync(CancellationToken cancellationToken) => reconciler.ReconcileAsync(cancellationToken);
}
