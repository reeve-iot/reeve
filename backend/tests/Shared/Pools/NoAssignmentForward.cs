using Reeve.Application.Configuration;
using Reeve.Infrastructure.Plugins.Pools;

namespace Reeve.Tests.Shared;

internal sealed class NoAssignmentForward : IPoolAssignmentForward
{
    public static NoAssignmentForward Instance { get; } = new();

    public Task<bool> ForwardAsync(Guid actorUserId, CapabilityCaller caller, string pluginTypeId, string poolId, CancellationToken cancellationToken) =>
        Task.FromResult(false);
}
