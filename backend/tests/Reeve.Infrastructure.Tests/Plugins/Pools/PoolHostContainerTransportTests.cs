using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class PoolHostContainerTransportTests : PooledManagerTestBase, IAsyncLifetime
{
    private const string OtherPool = "garage";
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
        replica.PoolId.Should().Be(PoolIds.Default);
        replica.ProcessId.Should().Be(process.ProcessId);
        PoolOfRunning().Should().Be(PoolIds.Default);
        ConnectedPoolProcess.BuildsIn(process.FilesDirectory).Should().ContainSingle("the pool fetched a build of the fixture");
    }

    [Fact]
    public async Task A_container_without_a_transport_connects_a_process_over_the_websocket()
    {
        await StartContainerAsync(new PoolHostContainerOptions { PluginsDirectory = _root });
        var process = container!.ConnectedProcess;

        var (replica, probe) = await StartInstanceAsync();

        process.Should().NotBeNull("the default transport is a process that connects over the WebSocket");
        await probe.WaitForLineAsync($"started {process!.ProcessId}");
        container.Launcher.Launched.Should().BeEmpty("a backend that launches no default pool starts no child process");
        replica.ProcessId.Should().Be(process.ProcessId);
    }

    [Fact]
    public async Task A_container_over_the_websocket_under_a_frozen_clock_runs_an_instance_in_the_connecting_process()
    {
        var clock = new ObservedTimeProvider();
        await StartContainerAsync(new PoolHostContainerOptions
        {
            Transport = PoolTransport.WebSocket,
            Clock = clock,
            HeartbeatSeconds = 30,
            PluginsDirectory = _root,
        });
        var process = container!.ConnectedProcess!;

        var (replica, probe) = await StartInstanceAsync();

        await probe.WaitForLineAsync($"started {process.ProcessId}");
        replica.ProcessId.Should().Be(process.ProcessId);
        clock.CreatedCount(TimeSpan.FromSeconds(30) * PoolLiveness.Multiple).Should().BePositive("the backend side of the session runs its liveness timer on the controlled clock");
        PoolOfRunning().Should().Be(PoolIds.Default);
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
    public void A_container_over_the_websocket_with_a_clock_refuses_a_heartbeat_other_than_30()
    {
        var build = () => PoolHostContainer.Build(new PoolHostContainerOptions
        {
            Transport = PoolTransport.WebSocket,
            Clock = new ObservedTimeProvider(),
            HeartbeatSeconds = 5,
        });

        build.Should().Throw<InvalidOperationException>().WithMessage("*heartbeat 30*");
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
    public async Task A_block_rig_over_the_websocket_loses_its_pool_and_gets_one_back()
    {
        await using var rig = await PooledBlockEngineRig.StartAsync(PoolTransport.WebSocket);
        var lostProcessId = rig.Container.ConnectedProcess!.ProcessId;
        var lost = await rig.Container.ReplicaAsync();

        var returned = await rig.KillAndAwaitRelaunchAsync();
        var newProcess = rig.Container.ConnectedProcess!;
        await rig.RunAsync(PooledBlockEngineRig.Flow()
            .Block("count", "pool-fixture.counting")
            .Capture("counted", "count", new Take("Process", "Process")));

        lost.ProcessId.Should().Be(lostProcessId);
        newProcess.ProcessId.Should().NotBe(lostProcessId);
        returned.ReplicaId.Should().NotBe(lost.ReplicaId);
        returned.ProcessId.Should().Be(newProcess.ProcessId);
        lost.Lost.IsCancellationRequested.Should().BeTrue("the grace passed before the new process connected");
        rig.Capture.Of("counted")["Process"].Should().Be((long)newProcess.ProcessId);
    }

    [Fact]
    public async Task A_container_over_the_websocket_under_a_frozen_clock_loses_its_pool_and_gets_one_back_without_ending_another_pool()
    {
        var clock = new ObservedTimeProvider();
        await StartContainerAsync(new PoolHostContainerOptions
        {
            Transport = PoolTransport.WebSocket,
            Clock = clock,
            HeartbeatSeconds = 30,
            PluginsDirectory = _root,
        });
        await container!.StartExternalPoolAsync(OtherPool);
        var other = await container.ExternalReplicaAsync(OtherPool);
        var lostProcessId = container.ConnectedProcess!.ProcessId;
        var lost = await container.ReplicaAsync();
        var before = clock.GetUtcNow();

        await container.LosePoolAsync();
        container.PoolDirectory.TryGetLocal(PoolIds.Default).Should().BeNull("the replica is unpublished when the pool is lost");
        lost.Lost.IsCancellationRequested.Should().BeFalse("the grace has not passed");
        var returned = await container.PoolReturnsAsync();
        var (replica, probe) = await StartInstanceAsync();

        await probe.WaitForLineAsync($"started {container.ConnectedProcess!.ProcessId}");
        lost.Lost.IsCancellationRequested.Should().BeTrue();
        clock.GetUtcNow().Should().Be(before + container.ExternalSessions.Grace, "the container advanced the clock by the grace and by nothing else");
        returned.ReplicaId.Should().NotBe(lost.ReplicaId);
        replica.ReplicaId.Should().Be(returned.ReplicaId);
        container.ConnectedProcess.ProcessId.Should().NotBe(lostProcessId);
        container.PoolDirectory.TryGetLocal(OtherPool).Should().BeSameAs(other, "the session of the other pool was kept alive while the clock passed the grace");
        other.Lost.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task A_clustered_replica_that_lost_the_session_of_its_pool_restarts_the_instance_into_a_skip_without_a_fault_and_starts_it_when_the_pool_returns()
    {
        var clock = new ObservedTimeProvider();
        await StartContainerAsync(new PoolHostContainerOptions
        {
            Transport = PoolTransport.WebSocket,
            Clustered = true,
            Clock = clock,
            HeartbeatSeconds = 30,
            PluginsDirectory = _root,
        });
        var (_, probe) = await StartInstanceAsync();
        container!.HostRule.Holds(PoolIds.Default).Should().BeFalse("the replica hosts the pool while it holds the session");

        await container.LosePoolAsync();
        var restarted = await manager!.RestartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard);

        container.HostRule.Holds(PoolIds.Default).Should().BeTrue();
        restarted.Should().Be(new Reeve.Infrastructure.Plugins.Runtime.CallResult.NotStarted(Reeve.Infrastructure.Plugins.Runtime.NotStartedReason.NotPoolHost));
        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
        manager.GetHealthSnapshot(_instanceId).FaultedReason.Should().BeNull();

        var returned = await container.PoolReturnsAsync();
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard));
        await probe.WaitForLineAsync($"started {returned.ProcessId}");
    }

    [Fact]
    public async Task A_container_over_pipes_loses_its_pool_and_gets_one_back()
    {
        await StartContainerAsync(PoolTransport.Pipes);
        var lost = await container!.ReplicaAsync();

        await container.LosePoolAsync();
        var returned = await container.PoolReturnsAsync();
        var (replica, probe) = await StartInstanceAsync();

        await probe.WaitForLineAsync($"started {returned.ProcessId}");
        replica.ReplicaId.Should().Be(returned.ReplicaId);
        returned.ReplicaId.Should().NotBe(lost.ReplicaId);
        returned.ProcessId.Should().NotBe(lost.ProcessId);
        container.Launcher.Launched.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_container_whose_grace_equals_the_due_time_of_another_timer_fails_with_a_text()
    {
        await StartContainerAsync(new PoolHostContainerOptions { Transport = PoolTransport.WebSocket, HeartbeatSeconds = 5, PluginsDirectory = _root });
        await StartInstanceAsync();

        var lose = () => container!.LosePoolAsync();

        await lose.Should().ThrowAsync<InvalidOperationException>().WithMessage("*grace*equals the due time of no other timer*");
    }

    private Task StartContainerAsync(PoolTransport transport) =>
        StartContainerAsync(new PoolHostContainerOptions { Transport = transport, PluginsDirectory = _root });

    private async Task StartContainerAsync(PoolHostContainerOptions options)
    {
        container = PoolHostContainer.Build(options);
        manager = NewManager(pooledTypes: container.Types, poolHostRule: container.HostRule);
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
