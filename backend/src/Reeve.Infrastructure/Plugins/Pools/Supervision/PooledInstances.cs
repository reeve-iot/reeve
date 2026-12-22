using Microsoft.Extensions.Logging;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Supervision;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

public interface IPooledInstances
{
    bool Owns(Guid instanceId);

    bool IsRunning(Guid instanceId);

    string? PoolOf(Guid instanceId);

    bool ServesLiveType(string pluginTypeId);

    void Ensure();

    void ResetBackoffs();

    PluginHealthReport? HealthOf(Guid instanceId);

    Task<PoolOperation> OperateAsync(Guid instanceId, PoolOperationKind kind, CancellationToken cancellationToken);

    Task<PooledStart> WhenStartedAsync(Guid instanceId, TimeSpan deadline, CancellationToken cancellationToken);

    IReadOnlyList<(Guid InstanceId, string PluginTypeId, string PoolId)> Running();
}

internal sealed partial class PooledInstances(
    IConfigView<PluginConfig> config,
    PluginRegistry registry,
    PooledProxies proxies,
    PoolEnsureSignal signal,
    IPoolApplies applies,
    IPoolOperations operations,
    Func<Reeve.Infrastructure.Plugins.Pools.Clients.IPoolClientRoster> clients,
    TimeProvider clock,
    ILogger<PooledInstances> logger) : IPooledInstances
{
    public bool Owns(Guid instanceId) =>
        config.TryGet() is { } current
        && current.Instances.Rows.TryGetValue(instanceId, out var row)
        && IsPooledType(current, row.PluginTypeId);

    public bool IsRunning(Guid instanceId) => proxies.IsRunning(instanceId);

    public string? PoolOf(Guid instanceId) => proxies.PoolOf(instanceId);

    public bool ServesLiveType(string pluginTypeId) =>
        config.TryGet()?.Assignments.TryPoolOf(pluginTypeId) is { } poolId
        && clients().Connected().Any(pool => string.Equals(pool.PoolId, poolId, StringComparison.Ordinal));

    public PluginHealthReport? HealthOf(Guid instanceId) => proxies.HealthOf(instanceId);

    public IReadOnlyList<(Guid InstanceId, string PluginTypeId, string PoolId)> Running() => proxies.Running();

    public Task<PoolOperation> OperateAsync(Guid instanceId, PoolOperationKind kind, CancellationToken cancellationToken) =>
        operations.OperateAsync(instanceId, kind, cancellationToken);

    public async Task<PooledStart> WhenStartedAsync(Guid instanceId, TimeSpan deadline, CancellationToken cancellationToken)
    {
        using var limit = new CancellationTokenSource(deadline, clock);
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        try
        {
            return await StartedAsync(instanceId, bound.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return new PooledStart.Unconfirmed();
        }
    }

    public void Ensure() => signal.Notify();

    public void ResetBackoffs() => signal.Notify();

    private bool IsPooledType(PluginConfig current, string pluginTypeId) =>
        current.Assignments.TryPoolOf(pluginTypeId) is not null
        || registry.FindRegistered(pluginTypeId)?.Factory is PooledPluginFactory;

    private async Task<PooledStart> StartedAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        if (config.TryGet()?.PoolOf(instanceId) is { } poolId && await RefusalOfAsync(poolId, instanceId, cancellationToken).ConfigureAwait(false) is { } refusal)
        {
            return new PooledStart.Failed(refusal);
        }

        if (proxies.StateOf(instanceId) is InstanceState.Failed)
        {
            await operations.OperateAsync(instanceId, PoolOperationKind.Start, cancellationToken).ConfigureAwait(false);
        }

        return await proxies.WhenStartedAsync(instanceId, cancellationToken).ConfigureAwait(false);
    }

    private async Task<Fault?> RefusalOfAsync(string poolId, Guid instanceId, CancellationToken cancellationToken)
    {
        try
        {
            return await applies.ApplyAsync(poolId, cancellationToken).ConfigureAwait(false) is PoolApplied.Observed applied
                && applied.Refused.FirstOrDefault(refused => refused.InstanceId == instanceId) is { } found
                ? new Fault(InstanceFaults.NotStartable, found.Text, new Dictionary<string, string>())
                : null;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not OutOfMemoryException)
        {
            LogNotApplied(logger, exception, poolId, instanceId);
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The desired set of the pool {PoolId} could not be applied for the start of the plugin instance {InstanceId}; the next pass of the pool tries again.")]
    private static partial void LogNotApplied(ILogger logger, Exception exception, string poolId, Guid instanceId);
}
