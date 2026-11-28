using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.Cluster;

public interface IOwnershipCoordinationMode
{
    bool IsClustered { get; }
}

public sealed class OwnershipCoordinationMode : IOwnershipCoordinationMode
{
    public OwnershipCoordinationMode(IOptions<CoordinationOptions> coordination)
        => IsClustered = coordination.Value.Clustered ?? false;

    public bool IsClustered { get; }
}
