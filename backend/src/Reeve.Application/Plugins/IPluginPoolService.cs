using Reeve.Application.Configuration;

namespace Reeve.Application.Plugins;

public interface IPluginPoolService
{
    Task AssignAsync(
        Guid actorUserId, string pluginTypeId, string poolId,
        CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);
}

public sealed class PoolAssignmentRefusedException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
