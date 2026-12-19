using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Files;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginHost.Loading;
using Reeve.PluginAbstractions;
using Reeve.PluginPackaging.Loading;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

internal sealed class PooledReplica : IAsyncDisposable
{
    private readonly PooledCluster cluster;
    private readonly ConcurrentDictionary<Guid, PooledPlugin> running = new();
    private readonly List<ProbeFile> probes = [];

    public PooledReplica(PooledCluster cluster, string name, Action<IServiceCollection>? replace = null, bool captureCreates = false)
    {
        this.cluster = cluster;
        Name = name;
        Container = PoolHostContainer.Build(new PoolHostContainerOptions()
        {
            Clock = cluster.Time,
            Steps = cluster.Steps,
            HeartbeatSeconds = 30,
            CaptureCreates = captureCreates,
            Replace = replace,
        });
        recovery = Container.NewSessionLossCleanup();
    }

    private readonly PoolSessionLossCleanup recovery;

    public string Name { get; }

    public PoolHostContainer Container { get; }

    public PooledBindings Bindings => Container.Bindings;

    public RecordingLoggerProvider Logs => Container.Logs;

    public ProbeFile NewProbe()
    {
        var probe = new ProbeFile();
        probes.Add(probe);
        return probe;
    }

    public async Task StartAsync()
    {
        await Container.StartAsync().GuardedAsync($"the supervisor of {Name} to start");
        await recovery.StartAsync(CancellationToken.None).GuardedAsync($"the loss recovery of {Name} to start");
    }

    public Task<PoolReplica> ReplicaAsync() =>
        Container.PoolDirectory.WaitForLocalAsync(PoolIds.Default, CancellationToken.None).GuardedAsync($"a pool replica to be published on {Name}");

    public async Task<PooledPlugin> StartPluginAsync(PooledPluginFactory pluginFactory, Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
    {
        var plugin = (PooledPlugin)pluginFactory.Create(instanceId, config, host);
        running[instanceId] = plugin;
        await plugin.StartAsync(CancellationToken.None).GuardedAsync($"instance {instanceId:N} to start on {Name}");
        return plugin;
    }

    public PooledPluginFactory FactoryOf(string assemblyName, string pluginTypeId)
    {
        var path = PoolFixtureAssemblies.PathOf(assemblyName);
        var descriptor = new PluginTypeDescriber().Describe(path, pluginTypeId);
        return PooledFactories.Of(descriptor, path, Container.Replicas, Container.Calls, Container.Bindings, cluster.Time, Container.Egress, NullLoggerFactory.Instance, TimeSpan.FromSeconds(3), PooledTestBudgets.Defaults, Container.Handles, 10_000, lists: Container.Services.GetRequiredService<IPluginFileLists>());
    }

    public async Task EndPluginAsync(Guid instanceId, PooledPlugin plugin)
    {
        running.TryRemove(instanceId, out _);
        await plugin.StopAsync(CancellationToken.None).GuardedAsync($"instance {instanceId:N} to stop on {Name}");
        await plugin.DisposeAsync().AsTask().GuardedAsync($"instance {instanceId:N} to be disposed on {Name}");
    }

    public ValueTask DisposeAsync() => RigCleanup.RunAllAsync(
        StopPluginsAsync,
        () => Container.DisposeAsync(),
        () =>
        {
            foreach (var probe in probes)
            {
                probe.Dispose();
            }

            return ValueTask.CompletedTask;
        });

    private async ValueTask StopPluginsAsync()
    {
        foreach (var plugin in running.Values)
        {
            try
            {
                await plugin.StopAsync(CancellationToken.None).WaitAsync(PooledCluster.Guard);
                await plugin.DisposeAsync().AsTask().WaitAsync(PooledCluster.Guard);
            }
            catch (Exception exception) when (exception is not TimeoutException)
            {
            }
        }
    }
}
