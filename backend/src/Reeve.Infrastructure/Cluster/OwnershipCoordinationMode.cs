using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.Cluster;

public interface IOwnershipCoordinationMode
{
    bool IsClustered { get; }
}

public sealed class OwnershipCoordinationMode : IOwnershipCoordinationMode
{
    public OwnershipCoordinationMode(IOptions<CoordinationOptions> coordination)
        => IsClustered = IsClusteredBy(coordination.Value);

    public static bool IsClusteredBy(CoordinationOptions? options) => options?.Clustered ?? false;

    public bool IsClustered { get; }
}
