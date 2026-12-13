using Reeve.Application.Configuration;

namespace Reeve.Infrastructure.Plugins.Pools;

public interface IPoolAssignmentForward
{
    Task<bool> ForwardAsync(Guid actorUserId, CapabilityCaller caller, string pluginTypeId, string poolId, CancellationToken cancellationToken);
}
