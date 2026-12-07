using Reeve.Application.Configuration;

namespace Reeve.Application.Plugins;

public interface IPluginPoolService
{
    Task AssignAsync(
        Guid actorUserId, string pluginTypeId, string poolId,
        CancellationToken cancellationToken = default, CapabilityCaller caller = CapabilityCaller.Actor);
}

public sealed class PoolAssignmentRefusedException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
