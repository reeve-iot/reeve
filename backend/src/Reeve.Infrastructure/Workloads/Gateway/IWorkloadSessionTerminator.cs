namespace Reeve.Infrastructure.Workloads.Gateway;

public interface IWorkloadSessionTerminator
{
    ValueTask<bool> TerminateAsync(Guid instanceId, string reason, CancellationToken cancellationToken = default);
}
