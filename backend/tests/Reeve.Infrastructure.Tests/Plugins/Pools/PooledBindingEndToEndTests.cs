using AwesomeAssertions;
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

public abstract class PooledBindingEndToEndTests(PoolTransport transport) : PooledManagerTestBase, IAsyncLifetime
{
    private const string FixtureTypeId = "pool-fixture";

    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly PoolHostFakes host = PoolHostFakes.Create();
    private readonly List<ProbeFile> probes = [];
    private readonly string gateDirectory = Directory.CreateTempSubdirectory("pool-gate-").FullName;
    private protected PoolHostContainer container = null!;
    private protected PluginInstanceManager manager = null!;

    public async ValueTask InitializeAsync()
    {
        container = PoolHostContainer.Build(new PoolHostContainerOptions { Transport = transport, PluginsDirectory = _root });
        manager = NewManager(pooledTypes: container.Types);
        HostServicesAre(host.Host);
        InstallPoolFixture();
        await container.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Guarded(manager.StopAllAsync(CancellationToken.None), "the manager to stop every instance");
        }
        finally
        {
            try
            {
                await container.DisposeAsync();
            }
            finally
            {
                foreach (var probe in probes)
                {
                    probe.Dispose();
                }

                Directory.Delete(gateDirectory, true);
            }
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
        var replica = await container.ReplicaAsync().WaitAsync(HangGuard);
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard));
        await probe.WaitForLineAsync($"started {replica.ProcessId}");
        var older = container.Bindings.FindInstance(_instanceId, replica.ReplicaId)!;
        SetConfig(("probe", probe.Path), ("hold-lease", "held-resource"), ("feed", "state"));

        try
        {
            RequireOk(await manager.RestartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard));
            await probe.WaitForLineAsync($"started {replica.ProcessId}", 2);
            await probe.WaitForLineAsync("lease-held");
            var newer = container.Bindings.FindInstance(_instanceId, replica.ReplicaId)!;
            newer.BindingId.Should().NotBe(older.BindingId);
            File.WriteAllText(gate, "go");
            await probe.WaitForLineAsync("leak-done");

            var lines = probe.Lines();
            lines.Should().Contain(["leak:acquire:ObjectDisposedException", "leak:subscribe:ObjectDisposedException", "leak:cache:ObjectDisposedException"], string.Join(" | ", lines));
            ownership.Calls.Should().Be(1);
            container.Leases.HeldBy(newer).Should().Be(1);
            container.Handles.Count<object>(newer).Should().Be(1);
            cache.ReceivedCalls().Should().BeEmpty();
        }
        finally
        {
            File.WriteAllText(gate, "go");
        }
    }

    private protected async Task<(PoolReplica Replica, ProbeFile Probe)> StartInstanceAsync()
    {
        var probe = new ProbeFile();
        probes.Add(probe);
        SetConfig(("probe", probe.Path));
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard));
        return (await container.ReplicaAsync().WaitAsync(HangGuard), probe);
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

public sealed class PooledBindingEndToEndTestsOverPipes() : PooledBindingEndToEndTests(PoolTransport.Pipes);

public sealed class PooledBindingEndToEndTestsOverWebSocket() : PooledBindingEndToEndTests(PoolTransport.WebSocket)
{
    [Fact]
    public async Task A_bound_instance_runs_in_the_connecting_process()
    {
        var (replica, probe) = await StartInstanceAsync();

        await probe.WaitForLineAsync($"started {container.ConnectedProcess!.ProcessId}");
        replica.PoolId.Should().Be(PoolHostContainer.ConnectingPoolId);
        container.Bindings.FindInstance(_instanceId, replica.ReplicaId).Should().NotBeNull();
    }
}
