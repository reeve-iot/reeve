namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal interface IWaitingInstanceStarts
{
    Task<int> RecoverInstancesAsync(Func<string, bool> ofPluginType, CancellationToken cancellationToken);
}
