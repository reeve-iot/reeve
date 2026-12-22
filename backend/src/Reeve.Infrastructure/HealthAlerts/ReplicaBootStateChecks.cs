using Microsoft.Extensions.Options;
using Reeve.Application.ReplicaStatus;
using Reeve.Infrastructure.Cluster;

namespace Reeve.Infrastructure.HealthAlerts;

internal sealed class ReplicaLivenessCheck(ReplicaLivenessStamper stamper) : IHealthAlertCheck
{
    public string Name => "Replica liveness";

    public TimeSpan Every => TimeSpan.FromMinutes(1);

    public Task RunAsync(CancellationToken cancellationToken) => stamper.StampAsync(cancellationToken);
}

internal sealed class ReplicaBootStateCheck(ReplicaBootStatePruner pruner, IOptions<CoordinationOptions> coordination) : IHealthAlertCheck
{
    public string Name => "Old boot states";

    public TimeSpan Every => TimeSpan.FromHours(1);

    public Task RunAsync(CancellationToken cancellationToken) => pruner.PruneAsync(coordination.Value.BootStateRetention, cancellationToken);
}
