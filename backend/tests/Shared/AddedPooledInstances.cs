using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Grains.Supervision;

namespace Reeve.Tests.Shared;

internal sealed class AddedPooledInstances(IPooledInstances real, AddedRemotePlugins added) : IPooledInstances
{
    public bool Owns(Guid instanceId) => Added(instanceId) || real.Owns(instanceId);

    public bool IsRunning(Guid instanceId) => Added(instanceId) || real.IsRunning(instanceId);

    public string? PoolOf(Guid instanceId) => added.FindAdded(instanceId)?.PoolId ?? real.PoolOf(instanceId);

    public bool ServesLiveType(string pluginTypeId) => real.ServesLiveType(pluginTypeId);

    public void Ensure() => real.Ensure();

    public void ResetBackoffs() => real.ResetBackoffs();

    public PluginHealthReport? HealthOf(Guid instanceId) =>
        added.FindAdded(instanceId) is { } remote ? remote.Plugin.GetHealth() : real.HealthOf(instanceId);

    public async Task<PoolOperation> OperateAsync(Guid instanceId, PoolOperationKind kind, CancellationToken cancellationToken)
    {
        if (!Added(instanceId))
        {
            return await real.OperateAsync(instanceId, kind, cancellationToken);
        }

        if (kind == PoolOperationKind.Stop)
        {
            added.Remove(instanceId);
        }

        return new PoolOperation.Accepted();
    }

    public Task<PooledStart> WhenStartedAsync(Guid instanceId, TimeSpan deadline, CancellationToken cancellationToken) =>
        Added(instanceId)
            ? Task.FromResult<PooledStart>(new PooledStart.Running())
            : real.WhenStartedAsync(instanceId, deadline, cancellationToken);

    public IReadOnlyList<(Guid InstanceId, string PluginTypeId, string PoolId)> Running() =>
        [.. real.Running(), .. added.Added.Select(remote => (remote.InstanceId, remote.PluginTypeId, remote.PoolId))];

    private bool Added(Guid instanceId) => added.FindAdded(instanceId) is not null;
}
