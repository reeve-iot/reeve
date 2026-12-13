namespace Reeve.Infrastructure.Plugins.Pools;

public interface IPoolHostRefusals
{
    Task<PoolHostRefusal?> ForInstanceAsync(Guid instanceId, string? pluginTypeId, CancellationToken cancellationToken);

    Task<PoolHostRefusal?> ForTypeAsync(string pluginTypeId, CancellationToken cancellationToken);

    Task<PoolHostRefusal?> ForPooledTypeAsync(string pluginTypeId, string poolId, CancellationToken cancellationToken);

    Task<PoolHostRefusal?> ForAssignmentAsync(string pluginTypeId, string poolId, CancellationToken cancellationToken);
}

public sealed record PoolHostRefusal(string Message, bool NamesOtherHost = false)
{
    public const string Code = Reeve.Application.Plugins.PluginInstanceNotPoolHostException.ErrorCode;
}
