using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Plugins.Declarations;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PooledPluginTypes(
    IPluginTypeDescriptorStore store,
    PluginAssemblyHashes hashes,
    PooledPluginFactories factories,
    IPoolReplicas replicas,
    PoolCalls calls,
    TimeProvider timeProvider) : IPooledPluginTypes
{
    public static readonly TimeSpan DescribeBudget = TimeSpan.FromSeconds(30);

    public async Task<IPluginFactory> ResolveAsync(string pluginTypeId, string assemblyPath, CancellationToken cancellationToken)
    {
        var hash = await hashes.OfAsync(assemblyPath, cancellationToken).ConfigureAwait(false);
        var descriptor = await DescriptorAsync(pluginTypeId, assemblyPath, hash, cancellationToken).ConfigureAwait(false);
        if (descriptor.Factory is null)
        {
            throw new PooledPluginCallException(
                PluginCallCodes.TypeNotFound,
                PoolCallLimits.CutMessage($"The pool described '{PoolCallLimits.CutMessage(descriptor.PluginTypeId)}' as a type without a plugin factory.")!);
        }

        return factories.Create(descriptor.PluginTypeId, null, assemblyPath, PluginDeclarations.Of(descriptor));
    }

    private async Task<PluginTypeDescriptor> DescriptorAsync(string pluginTypeId, string assemblyPath, string hash, CancellationToken cancellationToken)
    {
        var descriptor = await store.FindAsync(PoolIds.Default, pluginTypeId, hash, cancellationToken).ConfigureAwait(false);
        if (descriptor is not null)
        {
            return descriptor;
        }

        descriptor = await DescribeAsync(pluginTypeId, assemblyPath, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(descriptor.PluginTypeId, pluginTypeId, StringComparison.OrdinalIgnoreCase))
        {
            throw new PooledPluginCallException(
                PluginCallCodes.TypeNotFound,
                PoolCallLimits.CutMessage($"The pool described the plugin type '{PoolCallLimits.CutMessage(descriptor.PluginTypeId)}' when it was asked for '{pluginTypeId}'.")!);
        }

        await store.SaveAsync(PoolIds.Default, descriptor, hash, cancellationToken).ConfigureAwait(false);
        return descriptor;
    }

    private async Task<PluginTypeDescriptor> DescribeAsync(string pluginTypeId, string assemblyPath, CancellationToken cancellationToken)
    {
        var started = timeProvider.GetTimestamp();
        using var budget = new CancellationTokenSource(DescribeBudget, timeProvider);
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);
        PoolReplica running;
        try
        {
            running = await replicas.WaitForLocalAsync(PoolIds.Default, waiting.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw PooledCallFailures.PoolNotRunningForResolve($"The default pool did not come up within {DescribeBudget.TotalSeconds:0} s.");
        }

        var remaining = DescribeBudget - timeProvider.GetElapsedTime(started);
        try
        {
            return await calls.CallAsync(
                running.ReplicaId,
                LifecycleTargets.Describe,
                new DescribeTypeRequest(assemblyPath, pluginTypeId),
                PoolPluginJson.Default.DescribeTypeRequest,
                PoolPluginJson.Default.PluginTypeDescriptor,
                new PoolCallOptions(remaining > TimeSpan.Zero ? remaining : TimeSpan.FromMilliseconds(1), Class: PoolCallClass.Urgent),
                cancellationToken).ConfigureAwait(false);
        }
        catch (PoolCallException exception) when (exception.Code == PoolCallCodes.SessionEnded)
        {
            throw PooledCallFailures.PoolNotRunningForResolve(PooledPlugin.PoolNotRunningMessage);
        }
        catch (PoolCallException exception) when (exception.Code == PoolCallCodes.DeadlineExceeded)
        {
            throw PooledCallFailures.PoolNotRunningForResolve($"The default pool did not describe the type within {DescribeBudget.TotalSeconds:0} s.");
        }
        catch (PoolCallException exception)
        {
            throw PooledCallFailures.Map(exception);
        }
    }
}
