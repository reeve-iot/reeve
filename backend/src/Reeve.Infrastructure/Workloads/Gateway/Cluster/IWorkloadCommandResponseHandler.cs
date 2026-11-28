using Reeve.Adapters.Protocol;

namespace Reeve.Infrastructure.Workloads.Gateway.Cluster;

public interface IWorkloadCommandResponseHandler
{
    Task CompleteCommandFromResponseAsync(Guid instanceId, AdapterCommandResponse response, CancellationToken cancellationToken);

}
