using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Plugins.Pools.Leases;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using IWorkloadInstanceRepository = Reeve.Workloads.Abstractions.IWorkloadInstanceRepository;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public abstract class PooledAdapterEndToEndTests(PoolTransport transport) : PooledManagerTestBase, IAsyncLifetime
{
    private const string FixtureTypeId = "pool-fixture";
    private const string WorkloadId = "wl-1";
    private const string Source = "fixture-1";
    private protected static readonly TimeSpan Guard = PoolHostContainer.Guard;
    private protected static readonly Guid WorkloadInstance = Guid.Parse("0f3c8a54-7d21-4b6e-9a10-5c2e8d7b4f63");
    private static readonly WorkloadInstanceRef Workload = new(WorkloadInstance, WorkloadId);

    private readonly PoolHostFakes host = PoolHostFakes.Create();
    private readonly List<ProbeFile> probes = [];
    private protected PoolHostContainer container = null!;
    private protected PluginInstanceManager manager = null!;

    private protected DevicePipelineWorkloadSessionSink Sink => container.Services.GetRequiredService<DevicePipelineWorkloadSessionSink>();

    public async ValueTask InitializeAsync()
    {
        var instances = Substitute.For<IPluginInstanceManager>();
        instances.GetPlugin(Arg.Any<Guid>()).Returns(call => manager?.GetPlugin(call.Arg<Guid>()));
        instances.GetLoadedPlugin(Arg.Any<Guid>()).Returns(call => manager?.GetPlugin(call.Arg<Guid>()));
        var rows = Substitute.For<IWorkloadInstanceRepository>();
        rows.GetByIdAsync(WorkloadInstance, Arg.Any<CancellationToken>())
            .Returns(_ => Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance.Create(WorkloadInstance, _instanceId, FixtureTypeId, WorkloadId, DateTimeOffset.UtcNow));
        container = PoolHostContainer.Build(new PoolHostContainerOptions()
        {
            Transport = transport,
            PluginsDirectory = _root,
            Replace = services =>
            {
                services.RemoveAll<IPluginInstanceManager>();
                services.AddSingleton(instances);
                services.RemoveAll<IWorkloadInstanceRepository>();
                services.AddSingleton(rows);
                services.RemoveAll<Reeve.PluginAbstractions.Alerts.ISystemAlertBus>();
                services.AddSingleton(Substitute.For<Reeve.PluginAbstractions.Alerts.ISystemAlertBus>());
            },
        });
        manager = NewManager(pooledTypes: container.Types);
        HostServicesAre(host.Host);
        InstallPoolFixture();
        await container.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await manager.StopAllAsync(CancellationToken.None).GuardedAsync("the manager to stop every instance");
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
            }
        }
    }

    [Fact]
    public async Task A_snapshot_of_two_hundred_devices_reaches_the_plugin_in_order()
    {
        var probe = await StartAsync();
        var devices = Enumerable.Range(0, 200).Select(index => new DiscoveredDeviceMessage($"dev-{index}", "Acme")).ToList();
        var states = Enumerable.Range(0, 200).Select(index => new DeviceStateMessage($"dev-{index}", new Dictionary<string, object>())).ToList();

        await Sink.OnSnapshotAsync(WorkloadInstance, new SnapshotPayloadEnvelope(devices, states), CancellationToken.None).AsTask().GuardedAsync("the snapshot to be applied");

        var expected = Enumerable.Range(0, 200).Select(index => $"ingest:discovered:dev-{index}|Acme|||||none")
            .Concat(Enumerable.Range(0, 200).Select(index => $"ingest:state:dev-{index}||||"));
        probe.Lines().Where(line => line.StartsWith("ingest:", StringComparison.Ordinal)).Should().Equal(expected);
        container.ErrorsOf<DevicePipelineWorkloadSessionSink>().Should().BeEmpty();
    }

    [Fact]
    public async Task A_data_frame_an_observation_and_a_gap_notice_reach_the_plugin()
    {
        var probe = await StartAsync();
        var plugin = (PooledPlugin)manager.GetPlugin(_instanceId)!;
        var observation = new AdapterObservation(Workload, Guid.Parse("a1b2c3d4-0000-4000-8000-000000000001"), 42, "vendor.frame", "{\"on\":true}", "msg-7", new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero));

        await Sink.OnDataAsync(WorkloadInstance, new SessionEnvelope("m1", SessionFrameType.Data, JsonElement.Parse("{\"nodeId\":42}"), "vendor.frame"), CancellationToken.None)
            .AsTask().GuardedAsync("the data frame to be dispatched");
        await plugin.TryGetCapability<IAdapterObservationConsumer>()!.ObserveAsync(observation, CancellationToken.None).AsTask().GuardedAsync("the observation");
        await plugin.TryGetCapability<IAdapterObservationConsumer>()!.OnObservationGapAsync(new AdapterObservationGap(Workload, ObservationGapReason.OwnerIncomplete), CancellationToken.None).AsTask().GuardedAsync("the gap notice");

        probe.Lines().Should().Contain("ingest:data:vendor.frame|{\"nodeId\":42}");
        probe.Lines().Should().Contain($"observation:observe:{WorkloadInstance}|{WorkloadId}|a1b2c3d4-0000-4000-8000-000000000001|42|vendor.frame|{{\"on\":true}}|msg-7|2026-03-04T05:06:07.0000000+00:00");
        probe.Lines().Should().Contain("observation:gap:OwnerIncomplete");
        container.ErrorsOf<DevicePipelineWorkloadSessionSink>().Should().BeEmpty();
    }

    [Fact]
    public async Task A_checkpoint_made_by_one_copy_is_restored_into_the_next()
    {
        var probe = await StartAsync(("checkpoint", "complete"));
        var first = (PooledPlugin)manager.GetPlugin(_instanceId)!;

        var checkpoint = await first.TryGetCapability<IAdapterObservationCheckpointSource>()!.CreateCheckpointAsync(Workload, CancellationToken.None).AsTask().GuardedAsync("the checkpoint");
        RequireOk(await manager.RestartInstanceWithResultAsync(_instanceId, CancellationToken.None).GuardedAsync("the restart"));
        var second = (PooledPlugin)manager.GetPlugin(_instanceId)!;
        await second.TryGetCapability<IAdapterObservationCheckpointSource>()!.RestoreCheckpointAsync(Workload, checkpoint!.Json, CancellationToken.None).AsTask().GuardedAsync("the restore");

        second.Should().NotBeSameAs(first);
        checkpoint.Should().Be(new AdapterObservationCheckpoint("{\"fixture\":true}", true));
        probe.Lines().Should().ContainInOrder($"checkpoint-create:{WorkloadId}", $"checkpoint-restore:{WorkloadId}:{checkpoint.Json.Length}", $"checkpoint-restored:{WorkloadId}");
    }

    [Fact]
    public async Task A_reload_carries_drain_state_across_the_real_process()
    {
        var probe = await StartAsync(("drain", "state"));
        var first = (PooledPlugin)manager.GetPlugin(_instanceId)!;

        RequireOk(await manager.ReloadPluginInstanceWithResultAsync(_instanceId, CancellationToken.None).GuardedAsync("the reload"));

        ((PooledPlugin)manager.GetPlugin(_instanceId)!).Should().NotBeSameAs(first);
        probe.Lines().Should().ContainInOrder("drain-capture", "drain-restore:3:010203");
    }

    [Fact]
    public async Task A_command_of_the_instance_still_runs_while_one_adapter_frame_of_it_hangs_in_the_plugin()
    {
        var probe = NewProbe();
        var gate = Path.Combine(Path.GetDirectoryName(probe.Path)!, "adapter.gate");
        await StartAsync(probe, ("ingest", "wait"), ("adapter-gate", gate));
        var input = manager.GetInputPlugin(_instanceId)!;
        var frame = Sink.OnDataAsync(WorkloadInstance, DataFrame("hung"), CancellationToken.None).AsTask();

        try
        {
            await probe.WaitForLineAsync("ingest:data:vendor.frame|{\"after\":\"hung\"}").GuardedAsync("the plugin to take the frame");
            await input.SendDeviceCommandAsync(Source, "set-health", "\"Degraded\"", CancellationToken.None).GuardedAsync("the command while the frame hangs");

            frame.IsCompleted.Should().BeFalse("the frame still waits in the plugin");
        }
        finally
        {
            await File.WriteAllTextAsync(gate, string.Empty);
        }

        await frame.GuardedAsync("the released frame to end");
    }

    private protected static SessionEnvelope DataFrame(string marker) =>
        new("m", SessionFrameType.Data, JsonElement.Parse($"{{\"after\":\"{marker}\"}}"), "vendor.frame");

    private protected ProbeFile NewProbe()
    {
        var probe = new ProbeFile();
        probes.Add(probe);
        return probe;
    }

    private protected async Task<ProbeFile> StartAsync(params (string Key, string Value)[] config)
    {
        var probe = NewProbe();
        await StartAsync(probe, config);
        return probe;
    }

    private protected async Task StartAsync(ProbeFile probe, params (string Key, string Value)[] config)
    {
        var replica = await container.ReplicaAsync().GuardedAsync("the pool replica");
        SetConfig([("probe", probe.Path), .. config]);
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).GuardedAsync("the instance to start"));
        await probe.WaitForLineAsync($"started {replica.ProcessId}").GuardedAsync("the plugin to start in the pool");
    }
}

public sealed class PooledAdapterEndToEndTestsOverPipes() : PooledAdapterEndToEndTests(PoolTransport.Pipes)
{
    [Fact]
    public async Task After_the_pool_is_killed_frames_are_dropped_through_the_sink_s_log_and_flow_again_after_the_relaunch()
    {
        var probe = await StartAsync();
        var first = await container.ReplicaAsync();
        var restartMayRun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restarted = new TaskCompletionSource<CallResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var observingManager = Substitute.For<IPluginInstanceManager>();
        observingManager.RestartInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                await restartMayRun.Task;
                var result = await manager.RestartInstanceWithResultAsync(call.Arg<Guid>(), call.Arg<CancellationToken>());
                restarted.TrySetResult(result);
                return result;
            });
        var observed = new ObservedReplicas(container.PoolDirectory);
        await container.NewLossRecovery(observingManager, observed).StartAsync(CancellationToken.None);
        await observed.FirstServedAsync(Guard).GuardedAsync("the recovery to hold the first pool");
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        first.Lost.Register(() => lost.TrySetResult());

        try
        {
            container.Launcher.KillAll();
            await lost.Task.GuardedAsync("the pool to be lost");
            await Sink.OnDataAsync(WorkloadInstance, DataFrame("dropped"), CancellationToken.None).AsTask().GuardedAsync("the frame to be dropped");
        }
        finally
        {
            restartMayRun.TrySetResult();
        }

        container.ErrorsOf<DevicePipelineWorkloadSessionSink>().Should().ContainSingle().Which.Should().Contain("frame dropped");
        probe.Lines().Should().NotContain(line => line.Contains("dropped", StringComparison.Ordinal));
        RequireOk(await restarted.Task.GuardedAsync("the instance to restart in the relaunched pool"));
        await Sink.OnDataAsync(WorkloadInstance, DataFrame("flowing"), CancellationToken.None).AsTask().GuardedAsync("the frame after the relaunch");
        probe.Lines().Should().Contain("ingest:data:vendor.frame|{\"after\":\"flowing\"}");
        probe.Lines().Should().NotContain("ingest:data:vendor.frame|{\"after\":\"dropped\"}");
    }
}

public sealed class PooledAdapterEndToEndTestsOverWebSocket() : PooledAdapterEndToEndTests(PoolTransport.WebSocket)
{
    [Fact]
    public async Task The_adapter_plugin_started_through_the_manager_runs_in_the_connecting_process()
    {
        _ = await StartAsync();

        var replica = await container.ReplicaAsync().GuardedAsync("the connecting pool replica");
        replica.PoolId.Should().Be(PoolHostContainer.ConnectingPoolId);
        replica.ProcessId.Should().Be(container.ConnectedProcess!.ProcessId);
    }
}
