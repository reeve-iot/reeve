using Microsoft.Extensions.Options;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PooledPluginTypes(
    IPluginTypeDescriptorStore store,
    IPoolReplicas replicas,
    PooledInstances instances,
    TimeProvider timeProvider,
    IOptions<PluginPoolsOptions> options) : IPooledPluginTypes
{
    public static readonly TimeSpan DescribeBudget = TimeSpan.FromSeconds(30);

    private readonly HashSet<string> listed = new(options.Value.Default.Types, StringComparer.OrdinalIgnoreCase);

    public bool RunsInPool(string pluginTypeId) => listed.Contains(pluginTypeId);

    public async Task<IPluginFactory> ResolveAsync(string pluginTypeId, string assemblyPath, CancellationToken cancellationToken)
    {
        var hash = await HashAsync(assemblyPath, cancellationToken).ConfigureAwait(false);
        var descriptor = await store.FindAsync(pluginTypeId, hash, cancellationToken).ConfigureAwait(false);
        if (descriptor is null)
        {
            descriptor = await DescribeAsync(pluginTypeId, assemblyPath, cancellationToken).ConfigureAwait(false);
            await store.SaveAsync(descriptor, hash, cancellationToken).ConfigureAwait(false);
        }

        return new PooledPluginFactory(descriptor, assemblyPath, replicas, instances, timeProvider);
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
        var running = await replicas.WaitForLocalAsync(PoolIds.Default, cancellationToken).ConfigureAwait(false);
        if (running.Lost.IsCancellationRequested)
        {
            throw PooledCallFailures.PoolNotRunning();
        }

        try
        {
            return await running.Caller.CallAsync(
                PluginTargets.Describe,
                new DescribeTypeRequest(assemblyPath, pluginTypeId),
                PoolPluginJson.Default.DescribeTypeRequest,
                PoolPluginJson.Default.PluginTypeDescriptor,
                new PoolCallOptions(DescribeBudget),
                cancellationToken).ConfigureAwait(false);
        }
        catch (PoolCallException exception)
        {
            throw PooledCallFailures.Map(exception);
        }
    }
}
