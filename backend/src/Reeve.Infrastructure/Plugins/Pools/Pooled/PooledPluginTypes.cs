using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Plugins.Pools.Egress;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PooledPluginTypes(
    IPluginTypeDescriptorStore store,
    IPoolReplicas replicas,
    PooledInstances instances,
    TimeProvider timeProvider,
    IOptions<PluginPoolsOptions> options,
    PoolEgressAccess egress) : IPooledPluginTypes
{
    public static readonly TimeSpan DescribeBudget = TimeSpan.FromSeconds(30);

    private readonly HashSet<string> listed = new(options.Value.Default.Types, StringComparer.OrdinalIgnoreCase);

    public bool RunsInPool(string pluginTypeId) => listed.Contains(pluginTypeId);

    public async Task<IPluginFactory> ResolveAsync(string pluginTypeId, string assemblyPath, CancellationToken cancellationToken)
    {
        var hash = await HashAsync(assemblyPath, cancellationToken).ConfigureAwait(false);
        var descriptor = await store.FindAsync(PoolIds.Default, pluginTypeId, hash, cancellationToken).ConfigureAwait(false);
        if (descriptor is null)
        {
            descriptor = await DescribeAsync(pluginTypeId, assemblyPath, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(descriptor.PluginTypeId, pluginTypeId, StringComparison.OrdinalIgnoreCase))
            {
                throw new PooledPluginCallException(
                    PluginCallCodes.TypeNotFound,
                    PoolCallLimits.CutMessage($"The pool described the plugin type '{PoolCallLimits.CutMessage(descriptor.PluginTypeId)}' when it was asked for '{pluginTypeId}'.")!);
            }

            await store.SaveAsync(PoolIds.Default, descriptor, hash, cancellationToken).ConfigureAwait(false);
        }

        return new PooledPluginFactory(descriptor, assemblyPath, replicas, instances, timeProvider, egress);
    }

    private static async Task<string> HashAsync(string assemblyPath, CancellationToken cancellationToken)
    {
        try
        {
            return await PluginAssemblyShaHasher.ComputeAsync(assemblyPath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new PooledPluginCallException(
                PluginCallCodes.AssemblyNotLoadable,
                $"The assembly {assemblyPath} cannot be read: {exception.Message}");
        }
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

        if (running.Lost.IsCancellationRequested)
        {
            throw PooledCallFailures.PoolNotRunningForResolve(PooledPlugin.PoolNotRunningMessage);
        }

        var remaining = DescribeBudget - timeProvider.GetElapsedTime(started);
        try
        {
            return await running.Caller.CallAsync(
                PluginTargets.Describe,
                new DescribeTypeRequest(assemblyPath, pluginTypeId),
                PoolPluginJson.Default.DescribeTypeRequest,
                PoolPluginJson.Default.PluginTypeDescriptor,
                new PoolCallOptions(remaining > TimeSpan.Zero ? remaining : TimeSpan.FromMilliseconds(1), Urgent: true),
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
