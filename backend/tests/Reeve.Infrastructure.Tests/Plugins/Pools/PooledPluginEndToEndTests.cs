using System.Diagnostics;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using Xunit;
using Reeve.Infrastructure.Tests.Plugins.Pools.Egress;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class PooledPluginEndToEndTests : PooledManagerTestBase, IAsyncLifetime
{
    private const string FixtureTypeId = "pool-fixture";
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly CapturingPoolLauncher launcher = new();
    private readonly PooledInstances instances = new();
    private readonly PoolHostFakes host = PoolHostFakes.Create();
    private readonly List<IAsyncDisposable> started = [];
    private readonly List<ProbeFile> probes = [];
    private DefaultPoolSupervisor supervisor = null!;
    private PluginInstanceManager manager = null!;

    public async ValueTask InitializeAsync()
    {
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
            [new BaselineHostEndpoints(new HostEndpoints(instances, NullLogger<HostEndpoints>.Instance))],
            new TestHostApplicationLifetime());
        var types = new PooledPluginTypes(
            StoredFixtureDescriptor(),
            supervisor,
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
            foreach (var service in started)
            {
                await service.DisposeAsync();
            }

            await Guarded(manager.StopAllAsync(CancellationToken.None), "the manager to stop every instance");
            await Guarded(supervisor.StopAsync(CancellationToken.None), "the supervisor to stop the pool process");
        }
        finally
        {
            await launcher.KillAllAndWaitAsync();
            supervisor.Dispose();
            foreach (var probe in probes)
            {
                probe.Dispose();
            }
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

    private ProbeFile NewProbe()
    {
        var probe = new ProbeFile();
        probes.Add(probe);
        return probe;
    }

    [Fact]
    public async Task A_listed_plugin_runs_in_the_pool_process_and_its_device_event_reaches_the_backend_sink()
    {
        var probe = NewProbe();
        SetConfig(("emit", "discover"), ("probe", probe.Path));
        var replica = await supervisor.WaitForLocalAsync(PoolIds.Default, CancellationToken.None).WaitAsync(HangGuard);

        var result = await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard);

        RequireOk(result);
        await host.Events.Received(1).DeviceDiscoveredAsync(
            Arg.Is<TypedDiscoveredDevice>(device => device.SourceId == "fixture-1"), Arg.Any<CancellationToken>());
        replica.ProcessId.Should().NotBe(Environment.ProcessId);
        probe.Lines().Should().Contain($"started {replica.ProcessId}");
        manager.GetHealth(_instanceId).Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task Instances_restart_on_the_next_replica_after_the_pool_is_killed()
    {
        var probe = NewProbe();
        SetConfig(("probe", probe.Path));
        var first = await supervisor.WaitForLocalAsync(PoolIds.Default, CancellationToken.None).WaitAsync(HangGuard);
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard));
        await probe.WaitForLineAsync($"started {first.ProcessId}");
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restarted = new TaskCompletionSource<CallResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gatedManager = Substitute.For<IPluginInstanceManager>();
        gatedManager.RestartInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                await gate.Task;
                var result = await manager.RestartInstanceWithResultAsync(call.Arg<Guid>(), call.Arg<CancellationToken>());
                restarted.TrySetResult(result);
                return result;
            });
        var observed = new ObservedReplicas(supervisor);
        var recovery = new PoolLossRecovery(observed, instances, gatedManager, NullLogger<PoolLossRecovery>.Instance);
        started.Add(new StoppedRecovery(recovery));
        await recovery.StartAsync(CancellationToken.None);
        await observed.FirstServedAsync(HangGuard);
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = first.Lost.Register(() => lost.TrySetResult());

        using (var child = Process.GetProcessById(first.ProcessId))
        {
            child.Kill();
        }

        await lost.Task.WaitAsync(HangGuard);
        var faulted = manager.GetHealth(_instanceId);
        gate.SetResult();
        RequireOk(await restarted.Task.WaitAsync(HangGuard));
        var second = await supervisor.WaitForLocalAsync(PoolIds.Default, CancellationToken.None).WaitAsync(HangGuard);

        faulted.Status.Should().Be(PluginHealthStatus.Faulted);
        faulted.Message.Should().Be(PooledPlugin.PoolNotRunningMessage);
        manager.GetHealth(_instanceId).Status.Should().Be(PluginHealthStatus.Healthy);
        second.ProcessId.Should().NotBe(first.ProcessId);
        probe.Lines().Should().Contain($"started {second.ProcessId}");
    }

    private sealed class StoppedRecovery(PoolLossRecovery recovery) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await recovery.StopAsync(CancellationToken.None);
            recovery.Dispose();
        }
    }
}
