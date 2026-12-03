using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Leases;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Pooled.Feeds;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Plugins.Pools.Egress;
using Reeve.Infrastructure.Tests.Plugins.Pools.Leases;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class PooledBindingEndToEndTests : PooledManagerTestBase, IAsyncLifetime
{
    private const string FixtureTypeId = "pool-fixture";

    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly CapturingPoolLauncher launcher = new();
    private readonly PooledHandles handles = new(TimeProvider.System, NullLogger<PooledHandles>.Instance);
    private readonly PoolHostFakes host = PoolHostFakes.Create();
    private readonly FakeHostLifetime lifetime = new();
    private readonly List<ProbeFile> probes = [];
    private readonly string gateDirectory = Directory.CreateTempSubdirectory("pool-gate-").FullName;
    private PooledLeases leases = null!;
    private PooledInstances instances = null!;
    private DefaultPoolSupervisor supervisor = null!;
    private PluginInstanceManager manager = null!;

    public async ValueTask InitializeAsync()
    {
        leases = new PooledLeases(
            new PoolCalls(() => supervisor),
            Options.Create(new ClusterMutexOptions()),
            TimeProvider.System,
            NullLogger<PooledLeases>.Instance,
            lifetime);
        instances = new PooledInstances([handles, leases], NullLogger<PooledInstances>.Instance);
        var endpoints = new HostEndpoints(instances, NullLogger<HostEndpoints>.Instance);
        var pool = new DefaultPoolOptions
        {
            HostPath = Path.Combine(AppContext.BaseDirectory, "Reeve.PluginHost.dll"),
            RestartDelay = TimeSpan.FromMilliseconds(100),
        };
        supervisor = new DefaultPoolSupervisor(
            launcher,
            Options.Create(new PluginPoolsOptions { Default = pool }),
            TimeProvider.System,
            NullLoggerFactory.Instance,
            [
                new BaselineHostEndpoints(endpoints),
                new LeaseHostEndpoints(endpoints, leases),
                new FeedHostEndpoints(endpoints, handles, new PoolCalls(() => supervisor), TimeProvider.System, NullLogger<FeedHostEndpoints>.Instance),
            ],
            new TestHostApplicationLifetime());
        var types = new PooledPluginTypes(
            StoredFixtureDescriptor(),
            supervisor,
            new PoolCalls(() => supervisor),
            instances,
            TimeProvider.System,
            Options.Create(new PluginPoolsOptions { Default = { Types = [FixtureTypeId] } }),
            PooledEgressParts.WithoutGates);
        manager = NewManager(pooledTypes: types);
        HostServicesAre(host.Host);
        InstallPoolFixture();
        await supervisor.StartAsync(CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Guarded(manager.StopAllAsync(CancellationToken.None), "the manager to stop every instance");
            await Guarded(supervisor.StopAsync(CancellationToken.None), "the supervisor to stop the pool process");
        }
        finally
        {
            await launcher.KillAllAndWaitAsync();
            supervisor.Dispose();
            await handles.DisposeAsync();
            lifetime.Dispose();
            foreach (var probe in probes)
            {
                probe.Dispose();
            }

            Directory.Delete(gateDirectory, true);
        }
    }

    [Fact]
    public async Task A_copy_that_outlives_its_restart_cannot_use_the_new_copys_state()
    {
        var ownership = ScriptedOwnership.Generating(resource => new FakeTimedLease(resource, TimeSpan.FromSeconds(27)));
        host.Host.TryGet<IPluginConnectionOwnership>().Returns(ownership);
        host.Host.Has<IPluginConnectionOwnership>().Returns(true);
        host.Host.TryGet<IDeviceReadAccess>().Returns(Substitute.For<IDeviceReadAccess>());
        host.Host.Has<IDeviceReadAccess>().Returns(true);
        var cache = Substitute.For<IPluginDistributedCache>();
        host.Host.TryGet<IPluginDistributedCache>().Returns(cache);
        host.Host.Has<IPluginDistributedCache>().Returns(true);
        var probe = new ProbeFile();
        probes.Add(probe);
        var gate = Path.Combine(gateDirectory, "leak");
        SetConfig(("probe", probe.Path), ("leak", gate));
        var replica = await supervisor.WaitForLocalAsync(PoolIds.Default, CancellationToken.None).WaitAsync(HangGuard);
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard));
        await probe.WaitForLineAsync($"started {replica.ProcessId}");
        var older = instances.Find(_instanceId, replica.ReplicaId)!;
        SetConfig(("probe", probe.Path), ("hold-lease", "held-resource"), ("feed", "state"));

        try
        {
            RequireOk(await manager.RestartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard));
            await probe.WaitForLineAsync($"started {replica.ProcessId}", 2);
            await probe.WaitForLineAsync("lease-held");
            var newer = instances.Find(_instanceId, replica.ReplicaId)!;
            newer.BindingId.Should().NotBe(older.BindingId);
            File.WriteAllText(gate, "go");
            await probe.WaitForLineAsync("leak-done");

            var lines = probe.Lines();
            lines.Should().Contain(["leak:acquire:ObjectDisposedException", "leak:subscribe:ObjectDisposedException", "leak:cache:ObjectDisposedException"], string.Join(" | ", lines));
            ownership.Calls.Should().Be(1);
            leases.HeldBy(newer).Should().Be(1);
            handles.Count<object>(newer).Should().Be(1);
            cache.ReceivedCalls().Should().BeEmpty();
        }
        finally
        {
            File.WriteAllText(gate, "go");
        }
    }

    private static async Task Guarded(Task waited, string waitedFor)
    {
        try
        {
            await waited.WaitAsync(HangGuard);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"The end-to-end rig waited {HangGuard.TotalSeconds:0} s for {waitedFor}.");
        }
    }
}
