using Reeve.Cluster;

namespace Reeve.Infrastructure.Cluster.Units;

public interface IOwnedJob
{
    Task RunAsync(OwnedContext context, CancellationToken stop);
}
