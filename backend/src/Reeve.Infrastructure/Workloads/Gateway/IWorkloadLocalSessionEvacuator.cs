namespace Reeve.Infrastructure.Workloads.Gateway;

public interface IWorkloadLocalSessionEvacuator
{
    ValueTask<bool> EvacuateLocalAsync(Guid instanceId, string reason, CancellationToken cancellationToken = default);
}
