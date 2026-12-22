using Reeve.Application.Workloads;

namespace Reeve.Infrastructure.HealthAlerts;

internal sealed class GatewayDiagnosticsCheck(IWorkloadSessionDiagnosticsPruner pruner) : IHealthAlertCheck
{
    public string Name => "Gateway diagnostics";

    public TimeSpan Every => TimeSpan.FromHours(1);

    public Task RunAsync(CancellationToken cancellationToken) => pruner.PruneAsync(cancellationToken);
}
