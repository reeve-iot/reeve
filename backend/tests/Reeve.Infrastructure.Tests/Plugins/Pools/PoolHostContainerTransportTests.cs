using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class PoolHostContainerTransportTests : PooledManagerTestBase, IAsyncLifetime
{
    private static readonly TimeSpan HangGuard = PoolHostContainer.Guard;

    private readonly PoolHostFakes host = PoolHostFakes.Create();
    private readonly List<ProbeFile> probes = [];
    private PoolHostContainer? container;
    private PluginInstanceManager? manager;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (manager is not null)
            {
                await manager.StopAllAsync(CancellationToken.None).WaitAsync(HangGuard);
            }
        }
        finally
        {
            try
            {
                if (container is not null)
                {
                    await container.DisposeAsync();
                }
            }
            finally
            {
                foreach (var probe in probes)
                {
                    probe.Dispose();
                }
            }
        }
    }

    [Fact]
    public async Task A_container_over_the_websocket_runs_an_instance_in_the_connecting_process()
    {
        await StartContainerAsync(PoolTransport.WebSocket);
        var process = container!.ConnectedProcess!;

        var (replica, probe) = await StartInstanceAsync();
        await probe.WaitForLineAsync($"started {process.ProcessId}");

        container.Launcher.Launched.Should().BeEmpty("a backend that launches no default pool starts no child process");
        container.PoolId.Should().Be(PoolIds.Default);
        replica.PoolId.Should().Be(PoolIds.Default);
        replica.ProcessId.Should().Be(process.ProcessId);
        PoolOfRunning().Should().Be(PoolIds.Default);
        ConnectedPoolProcess.BuildsIn(process.FilesDirectory).Should().ContainSingle("the pool fetched a build of the fixture");
    }

    [Fact]
    public async Task A_container_over_pipes_runs_an_instance_in_the_child_process()
    {
        await StartContainerAsync(PoolTransport.Pipes);

        var (replica, probe) = await StartInstanceAsync();
        await probe.WaitForLineAsync($"started {replica.ProcessId}");

        container!.ConnectedProcess.Should().BeNull();
        container.Launcher.Launched.Should().NotBeEmpty();
        replica.ProcessId.Should().Be(container.Launcher.Launched[0].ProcessId);
        PoolOfRunning().Should().Be(PoolIds.Default);
    }

    [Fact]
    public void A_container_over_the_websocket_refuses_a_clock()
    {
        var build = () => PoolHostContainer.Build(new PoolHostContainerOptions
        {
            Transport = PoolTransport.WebSocket,
            Clock = new FakeTimeProvider(),
        });

        build.Should().Throw<InvalidOperationException>().WithMessage("*clock*");
    }

    [Fact]
    public async Task A_block_rig_over_the_websocket_runs_a_block_in_the_connecting_process()
    {
        await using var rig = await PooledBlockEngineRig.StartAsync(PoolTransport.WebSocket);
        var flow = PooledBlockEngineRig.Flow()
            .Block("echo", "pool-fixture.echo", new Dictionary<string, object?> { ["Text"] = "hello" }, new { Mode = "Plain" })
            .Capture("echoed", "echo", new Take("Echoed", "Echoed"))
            .Block("count", "pool-fixture.counting")
            .Capture("counted", "count", new Take("Process", "Process"));

        await rig.RunAsync(flow);

        rig.Capture.Of("echoed")["Echoed"].Should().Be("hello");
        rig.Capture.Of("counted")["Process"].Should().Be((long)rig.Container.ConnectedProcess!.ProcessId);
        var replica = await rig.Container.ReplicaAsync();
        replica.PoolId.Should().Be(PoolIds.Default);
        replica.ProcessId.Should().Be(rig.Container.ConnectedProcess.ProcessId);
    }

    [Fact]
    public async Task A_block_rig_over_the_websocket_refuses_to_kill_its_pool()
    {
        await using var rig = await PooledBlockEngineRig.StartAsync(PoolTransport.WebSocket);
        var replica = await rig.Container.ReplicaAsync();

        var kill = () => rig.Container.KillPool(replica);
        kill.Should().Throw<InvalidOperationException>().WithMessage("*WebSocket*");
        var killAndRelaunch = () => rig.KillAndAwaitRelaunchAsync();
        await killAndRelaunch.Should().ThrowAsync<InvalidOperationException>().WithMessage("*WebSocket*");
    }

    private async Task StartContainerAsync(PoolTransport transport)
    {
        container = PoolHostContainer.Build(new PoolHostContainerOptions
        {
            Transport = transport,
            PluginsDirectory = _root,
        });
        manager = NewManager(pooledTypes: container.Types);
        HostServicesAre(host.Host);
        InstallPoolFixture();
        await container.StartAsync();
    }

    private async Task<(PoolReplica Replica, ProbeFile Probe)> StartInstanceAsync()
    {
        var probe = new ProbeFile();
        probes.Add(probe);
        SetConfig(("probe", probe.Path));
        RequireOk(await manager!.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard));
        return (await container!.ReplicaAsync(), probe);
    }

    private string? PoolOfRunning() => ((PooledPlugin)manager!.GetLoadedPlugin(_instanceId)!).PoolId;
}
