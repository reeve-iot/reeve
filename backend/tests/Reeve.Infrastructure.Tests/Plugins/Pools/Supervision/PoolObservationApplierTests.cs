using System.Diagnostics.Metrics;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Telemetry;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Supervision;

public sealed class PoolObservationApplierTests : IAsyncDisposable
{
    private const string Pool = "pool-a";
    private const string Type = "fixture.plugin";

    private readonly Guid instance = Guid.NewGuid();
    private readonly PluginRegistry registry = new(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([]));
    private readonly PluginRuntimeRecords records;
    private readonly List<Guid> stopCompleted = [];
    private readonly List<InstanceStatus> statuses = [];
    private readonly FixedPluginConfig config = new();
    private readonly DomainMetrics metrics = new(new PrivateMeterFactory());
    private readonly PluginInstanceManager manager;
    private readonly ResyncRequests resyncs;
    private readonly RealWorkloadIngestion ingestion;
    private readonly PoolObservationApplier applier;

    public PoolObservationApplierTests()
    {
        records = TestPluginRuntimeRecords.Create(registry);
        resyncs = new ResyncRequests();
        ingestion = new RealWorkloadIngestion(Guid.NewGuid(), instance, Type);
        manager = TestPluginInstanceManagers.Build(records, scopes: new ServiceCollection()
            .AddSingleton<IWorkloadSessionResyncRequester>(resyncs)
            .AddSingleton<IWorkloadDeviceIngestionResolver>(ingestion.Resolver)
            .BuildServiceProvider().GetRequiredService<IServiceScopeFactory>());
        records.InstanceStopCompleted += stopCompleted.Add;
        records.InstanceStatusChanged += record => statuses.Add(record.Status);
        config.Hold((instance, Type));
        applier = new PoolObservationApplier(() => manager, config, metrics, NullLogger<PoolObservationApplier>.Instance);
    }

    [Fact]
    public void A_failure_counts_one_plugin_error_until_the_instance_starts_again()
    {
        var errors = new List<string?>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meters) =>
        {
            if (instrument.Name == "reeve_plugin_errors_total")
            {
                meters.EnableMeasurementEvents(instrument);
            }
        };
        var ownType = $"{Type}.{instance:N}";
        config.Hold((instance, ownType));
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            var labels = tags.ToArray().ToDictionary(tag => tag.Key, tag => tag.Value as string);
            if (labels["plugin"] == ownType)
            {
                errors.Add(labels["error_type"]);
            }
        });
        listener.Start();

        applier.Apply(Pool, Observed(Failed("broke")));
        applier.Apply(Pool, Observed(Failed("broke")));
        errors.Should().Equal("x");

        applier.Apply(Pool, Observed(Running(1)));
        applier.Apply(Pool, Observed(Failed("broke")));
        errors.Should().Equal("x", "x");
    }

    [Fact]
    public void A_running_instance_is_recorded_as_running_and_clears_a_standing_fault()
    {
        applier.Apply(Pool, Observed(Failed("broke")));
        applier.Apply(Pool, Observed(Running(1)));

        records.Get(instance)!.Status.Should().Be(InstanceStatus.Running);
        manager.FaultedPlugins.Should().NotContainKey(instance);
    }

    [Fact]
    public void A_running_instance_is_recorded_at_the_version_without_its_build_metadata()
    {
        applier.Apply(Pool, Observed(Running(1, "2.0.0+abcdef0123456789")));

        records.Get(instance)!.Version.Should().Be("2.0.0");
    }

    [Fact]
    public void A_failed_instance_stands_faulted_with_the_fault_text()
    {
        applier.Apply(Pool, Observed(Failed("broke")));

        manager.FaultedPlugins[instance].ErrorMessage.Should().Be("broke");
        records.Get(instance)!.Status.Should().Be(InstanceStatus.Faulted);
    }

    [Fact]
    public void An_instance_observed_stopped_completes_its_stop_so_that_its_devices_can_be_marked_offline_once()
    {
        applier.Apply(Pool, Observed(Running(1)));

        applier.Apply(Pool, Observed(new ObservedInstance(instance, 0, new InstanceState.Stopped())));
        applier.Apply(Pool, Observed(new ObservedInstance(instance, 0, new InstanceState.Stopped())));

        records.Get(instance)!.Status.Should().Be(InstanceStatus.Stopped);
        stopCompleted.Should().Equal(instance);
    }

    [Fact]
    public void An_instance_that_leaves_the_observation_of_its_pool_counts_as_stopped_and_loses_its_fault()
    {
        applier.Apply(Pool, Observed(Failed("broke")));

        applier.Apply(Pool, Observed());

        records.Get(instance)!.Status.Should().Be(InstanceStatus.Stopped);
        manager.FaultedPlugins.Should().NotContainKey(instance);
        stopCompleted.Should().Equal(instance);
        applier.Apply(Pool, Observed());
        stopCompleted.Should().HaveCount(1, "the record of the instance was dropped");
    }

    [Fact]
    public void The_observation_of_another_pool_does_not_end_the_instances_of_this_one()
    {
        applier.Apply(Pool, Observed(Running(1)));

        applier.Apply("pool-b", Observed());

        records.Get(instance)!.Status.Should().Be(InstanceStatus.Running);
        stopCompleted.Should().BeEmpty();
    }

    [Fact]
    public void An_instance_the_replica_refuses_stands_faulted_with_the_cause_and_stands_no_more_when_it_is_listed_no_more()
    {
        applier.Refuse(Pool, [new RefusedInstance(instance, Type, "The manifest is missing.")]);

        manager.FaultedPlugins[instance].ErrorMessage.Should().Be("The manifest is missing.");
        records.Get(instance)!.Status.Should().Be(InstanceStatus.Faulted);

        applier.Refuse(Pool, []);

        manager.FaultedPlugins.Should().NotContainKey(instance);
    }

    [Fact]
    public void A_type_refused_here_while_a_peers_set_keeps_the_instance_running_causes_no_fault_no_occurrence_and_no_outage_on_repeated_passes()
    {
        applier.Apply(Pool, Observed(Running(1)));
        var occurrences = records.Occurrences.ForType(Type).Count;

        for (var pass = 0; pass < 3; pass++)
        {
            applier.Apply(Pool, Observed(Running(1)));
            applier.Refuse(Pool, [new RefusedInstance(instance, Type, "The manifest is missing.")]);
        }

        manager.FaultedPlugins.Should().NotContainKey(instance);
        records.Get(instance)!.Status.Should().Be(InstanceStatus.Running);
        records.Occurrences.ForType(Type).Count.Should().Be(occurrences);
        stopCompleted.Should().BeEmpty();
    }

    [Fact]
    public void A_type_refused_here_while_the_pool_lists_the_instance_starting_causes_no_fault()
    {
        applier.Apply(Pool, Observed(new ObservedInstance(instance, 0, new InstanceState.Starting())));

        applier.Refuse(Pool, [new RefusedInstance(instance, Type, "The manifest is missing.")]);

        manager.FaultedPlugins.Should().NotContainKey(instance);
    }

    [Fact]
    public void An_instance_whose_row_is_gone_loses_its_record_when_it_leaves_the_observation()
    {
        applier.Apply(Pool, Observed(Running(1)));
        config.Hold();

        applier.Apply(Pool, Observed());

        records.Get(instance).Should().BeNull();
    }

    [Fact]
    public void A_refusal_that_heals_leaves_the_instance_stopped_and_not_faulted_without_a_text()
    {
        applier.Refuse(Pool, [new RefusedInstance(instance, Type, "The manifest is missing.")]);

        applier.Refuse(Pool, []);

        records.Get(instance)!.Status.Should().Be(InstanceStatus.Stopped);
        manager.FaultedPlugins.Should().NotContainKey(instance);
    }

    [Fact]
    public void An_open_not_connected_alert_of_the_pool_faults_its_running_instances_with_the_unreachable_text_and_the_outage_recorder_sees_it()
    {
        applier.Apply(Pool, Observed(Running(1)));
        statuses.Clear();

        applier.Lose(Lost(Pool));

        manager.FaultedPlugins[instance].ErrorMessage.Should().Be(PooledProxies.PoolUnreachable);
        records.Get(instance)!.Status.Should().Be(InstanceStatus.Faulted);
        statuses.Should().Equal(InstanceStatus.Faulted);
        manager.SupervisorStates[instance].Should().Be(SupervisorState.PoolUnreachable);
    }

    [Fact]
    public void The_fault_of_an_instance_whose_pool_is_lost_names_that_pool_as_the_one_that_is_away()
    {
        applier.Apply(Pool, Observed(Running(1)));

        applier.Lose(Lost(Pool));

        manager.FaultedPlugins[instance].AwayPoolId.Should().Be(Pool);
    }

    [Fact]
    public void The_alert_staying_open_keeps_the_fault_through_passes_that_still_list_the_instance_running()
    {
        applier.Apply(Pool, Observed(Running(1)));
        applier.Lose(Lost(Pool));
        statuses.Clear();

        applier.Apply(Pool, Observed(Running(1)));
        applier.Lose(Lost(Pool));
        applier.Apply(Pool, Observed(new ObservedInstance(instance, 0, new InstanceState.Starting())));

        records.Get(instance)!.Status.Should().Be(InstanceStatus.Faulted);
        manager.FaultedPlugins.Should().ContainKey(instance);
        statuses.Should().BeEmpty();
    }

    [Fact]
    public void The_alert_clearing_and_the_next_observation_listing_the_instance_running_lifts_the_fault_and_the_outage()
    {
        applier.Apply(Pool, Observed(Running(1)));
        applier.Lose(Lost(Pool));
        statuses.Clear();

        applier.Lose(Lost());
        applier.Apply(Pool, Observed(Running(1)));

        manager.FaultedPlugins.Should().NotContainKey(instance);
        records.Get(instance)!.Status.Should().Be(InstanceStatus.Running);
        statuses.Should().Equal(InstanceStatus.Running);
        manager.SupervisorStates[instance].Should().Be(SupervisorState.Running);
    }

    [Fact]
    public void An_instance_that_returns_in_the_incarnation_it_had_keeps_its_record_and_counts_no_restart_and_another_incarnation_counts_one()
    {
        applier.Apply(Pool, Observed(Running(1)));
        var started = manager.GetHealthSnapshot(instance).RestartCount;
        applier.Lose(Lost(Pool));
        applier.Lose(Lost());

        applier.Apply(Pool, Observed(Running(1)));

        manager.GetHealthSnapshot(instance).RestartCount.Should().Be(started);
        records.Get(instance)!.Status.Should().Be(InstanceStatus.Running);

        applier.Lose(Lost(Pool));
        applier.Lose(Lost());
        applier.Apply(Pool, Observed(Running(2)));

        manager.GetHealthSnapshot(instance).RestartCount.Should().Be(started + 1);
    }

    [Fact]
    public void Without_an_open_alert_nothing_changes_however_often_the_pass_runs()
    {
        applier.Apply(Pool, Observed(Running(1)));
        statuses.Clear();

        for (var pass = 0; pass < 3; pass++)
        {
            applier.Lose(Lost());
            applier.Apply(Pool, Observed(Running(1)));
        }

        manager.FaultedPlugins.Should().NotContainKey(instance);
        records.Get(instance)!.Status.Should().Be(InstanceStatus.Running);
        statuses.Should().BeEmpty();
    }

    [Fact]
    public void The_alert_of_another_pool_changes_nothing_here()
    {
        applier.Apply(Pool, Observed(Running(1)));
        statuses.Clear();

        applier.Lose(Lost("pool-b"));

        manager.FaultedPlugins.Should().NotContainKey(instance);
        statuses.Should().BeEmpty();
    }

    [Fact]
    public void An_instance_that_is_stopped_or_failed_in_a_lost_pool_keeps_its_own_state()
    {
        applier.Apply(Pool, Observed(Failed("broke")));
        statuses.Clear();

        applier.Lose(Lost(Pool));

        manager.FaultedPlugins[instance].ErrorMessage.Should().Be("broke");
        manager.SupervisorStates[instance].Should().Be(SupervisorState.BackingOff);
        statuses.Should().BeEmpty();
    }

    [Fact]
    public void The_supervisor_state_follows_the_observation_and_goes_with_the_instance()
    {
        applier.Apply(Pool, Observed(new ObservedInstance(instance, 0, new InstanceState.Starting())));
        manager.SupervisorStates[instance].Should().Be(SupervisorState.Starting);

        applier.Apply(Pool, Observed(Running(1)));
        manager.SupervisorStates[instance].Should().Be(SupervisorState.Running);

        applier.Apply(Pool, Observed(new ObservedInstance(instance, 0, new InstanceState.Stopped())));
        manager.SupervisorStates.Should().NotContainKey(instance);

        applier.Refuse(Pool, [new RefusedInstance(instance, Type, "The manifest is missing.")]);
        manager.SupervisorStates[instance].Should().Be(SupervisorState.Refused);

        applier.Refuse(Pool, []);
        manager.SupervisorStates.Should().NotContainKey(instance);
    }

    [Fact]
    public async Task An_instance_observed_running_for_the_first_time_asks_its_workload_sessions_to_reconnect_for_a_fresh_snapshot()
    {
        applier.Apply(Pool, Observed(Running(1)));

        (await resyncs.NextAsync()).Should().Be(instance);
    }

    [Fact]
    public async Task The_same_incarnation_observed_again_and_a_lifted_pool_loss_ask_for_nothing_and_a_new_incarnation_asks_again()
    {
        applier.Apply(Pool, Observed(Running(1)));
        await resyncs.NextAsync();
        applier.Apply(Pool, Observed(Running(1)));
        applier.Lose(Lost(Pool));
        applier.Lose(Lost());
        applier.Apply(Pool, Observed(Running(1)));
        resyncs.Asked.Should().Be(1);

        applier.Apply(Pool, Observed(Running(2)));

        (await resyncs.NextAsync()).Should().Be(instance);
        resyncs.Asked.Should().Be(2);
    }

    [Fact]
    public async Task An_instance_observed_stopped_or_gone_takes_no_more_workload_frames_until_it_runs_again()
    {
        applier.Apply(Pool, Observed(Running(1)));
        (await ingestion.ResolvesAsync()).Should().BeTrue();

        applier.Apply(Pool, Observed(new ObservedInstance(instance, 0, new InstanceState.Stopped())));
        (await ingestion.ResolvesAsync()).Should().BeFalse();

        applier.Apply(Pool, Observed(Running(2)));
        (await ingestion.ResolvesAsync()).Should().BeTrue();

        applier.Apply(Pool, Observed());
        (await ingestion.ResolvesAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_new_incarnation_lifts_the_block_this_replica_put_on_the_frames_of_its_workload_sessions_before_they_reconnect()
    {
        applier.Apply(Pool, Observed(Running(1)));
        await resyncs.NextAsync();
        await ingestion.ResolvesAsync();
        await ingestion.Resolver.RetirePluginInstanceAsync(instance, blockFutureResolutions: false);
        (await ingestion.ResolvesAsync()).Should().BeFalse("the binding this replica issued was released when the pool restarted the instance");
        bool? resolvedWhenAsked = null;
        resyncs.WhileAsked = () => resolvedWhenAsked = ingestion.ResolvesAsync().AsTask().GetAwaiter().GetResult();

        applier.Apply(Pool, Observed(Running(2)));
        await resyncs.NextAsync();

        resolvedWhenAsked.Should().BeTrue("the snapshot the reconnecting session sends must reach the instance");
    }

    [Fact]
    public async Task An_instance_running_again_once_its_pool_is_reached_again_lifts_the_block_on_its_workload_frames_and_asks_for_a_fresh_snapshot()
    {
        applier.Apply(Pool, Observed(Running(1)));
        await resyncs.NextAsync();
        await ingestion.ResolvesAsync();
        applier.Lose(Lost(Pool));
        await ingestion.Resolver.RetirePluginInstanceAsync(instance, blockFutureResolutions: false);
        applier.Lose(Lost());

        applier.Apply(Pool, Observed(Running(1)));

        (await ingestion.ResolvesAsync()).Should().BeTrue();
        (await resyncs.NextAsync()).Should().Be(instance, "a snapshot that came under the block never reached the instance");
    }

    [Fact]
    public async Task A_new_incarnation_leaves_the_frames_of_an_instance_this_replica_never_blocked_flowing()
    {
        applier.Apply(Pool, Observed(Running(1)));
        await resyncs.NextAsync();
        (await ingestion.ResolvesAsync()).Should().BeTrue();
        var generation = ingestion.Resolver.LifecycleGenerationOf(instance);

        applier.Apply(Pool, Observed(Running(2)));
        await resyncs.NextAsync();

        (await ingestion.ResolvesAsync()).Should().BeTrue();
        ingestion.Resolver.LifecycleGenerationOf(instance).Should().Be(generation);
    }

    [Fact]
    public async Task An_observation_older_than_the_last_applied_of_its_pool_counts_no_restart_and_asks_for_no_resync()
    {
        applier.Apply(Pool, new PoolObserved("build", [Running(1)], ObservationStamps.At(5)));
        await resyncs.NextAsync();
        var started = manager.GetHealthSnapshot(instance).RestartCount;

        applier.Apply(Pool, new PoolObserved("build", [new ObservedInstance(instance, 0, new InstanceState.Starting())], ObservationStamps.At(4)));
        applier.Apply(Pool, new PoolObserved("build", [Running(1)], ObservationStamps.At(6)));

        records.Get(instance)!.Status.Should().Be(InstanceStatus.Running);
        manager.GetHealthSnapshot(instance).RestartCount.Should().Be(started);
        resyncs.Asked.Should().Be(1);
    }

    [Fact]
    public void An_observation_of_a_later_epoch_is_applied_whatever_its_sequence_and_a_late_one_of_the_earlier_epoch_changes_nothing()
    {
        applier.Apply(Pool, new PoolObserved("build", [Running(1)], ObservationStamps.InEpoch(1, 5)));

        applier.Apply(Pool, new PoolObserved("build", [Failed("reactivated supervisor")], ObservationStamps.InEpoch(2, 1)));
        applier.Apply(Pool, new PoolObserved("build", [Running(1)], ObservationStamps.InEpoch(1, 9)));

        manager.FaultedPlugins[instance].ErrorMessage.Should().Be("reactivated supervisor");
    }

    [Fact]
    public void An_observation_of_a_new_lineage_is_applied_whatever_its_epoch_and_sequence()
    {
        applier.Apply(Pool, new PoolObserved("build", [Running(1)], ObservationStamps.InEpoch(7, 5)));

        applier.Apply(Pool, new PoolObserved("build", [Failed("emptied supervisor state")], new ObservationStamp(Guid.NewGuid(), 1, 1)));

        manager.FaultedPlugins[instance].ErrorMessage.Should().Be("emptied supervisor state");
    }

    [Fact]
    public async Task A_resync_is_asked_once_the_observation_is_applied_so_that_another_thread_reaches_the_applier_meanwhile()
    {
        var reached = false;
        resyncs.WhileAsked = () => reached = Task.Run(() => applier.Lose(Lost())).Wait(TimeSpan.FromSeconds(10));

        applier.Apply(Pool, Observed(Running(1)));
        await resyncs.NextAsync();

        reached.Should().BeTrue();
    }

    [Fact]
    public void A_pool_no_longer_known_forgets_its_last_stamp_so_that_its_next_observation_is_applied_whatever_its_sequence()
    {
        applier.Apply(Pool, new PoolObserved("build", [Running(1)], ObservationStamps.At(5)));
        applier.Retain(new HashSet<string>(StringComparer.Ordinal) { Pool });
        applier.Apply(Pool, new PoolObserved("build", [Failed("kept pool")], ObservationStamps.At(4)));
        manager.FaultedPlugins.Should().NotContainKey(instance);

        applier.Retain(new HashSet<string>(StringComparer.Ordinal));
        applier.Apply(Pool, new PoolObserved("build", [Failed("forgotten pool")], ObservationStamps.At(4)));

        manager.FaultedPlugins[instance].ErrorMessage.Should().Be("forgotten pool");
    }

    public ValueTask DisposeAsync()
    {
        metrics.Dispose();
        return ingestion.DisposeAsync();
    }

    private sealed class PrivateMeterFactory : IMeterFactory
    {
        public Meter Create(MeterOptions options) => new(options.Name, options.Version, options.Tags, this);

        public void Dispose()
        {
        }
    }

    private sealed class ResyncRequests : IWorkloadSessionResyncRequester
    {
        private readonly System.Threading.Channels.Channel<Guid> asked = System.Threading.Channels.Channel.CreateUnbounded<Guid>();
        private int count;

        public int Asked => Volatile.Read(ref count);

        public Action? WhileAsked { get; set; }

        public ValueTask<int> RequestResyncAsync(Guid pluginInstanceId, CancellationToken cancellationToken = default)
        {
            WhileAsked?.Invoke();
            Interlocked.Increment(ref count);
            asked.Writer.TryWrite(pluginInstanceId);
            return ValueTask.FromResult(1);
        }

        public async Task<Guid> NextAsync() => await asked.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static IReadOnlySet<string> Lost(params string[] pools) => new HashSet<string>(pools);

    private ObservedInstance Failed(string message) =>
        new(instance, 0, new InstanceState.Failed(new Fault("x", message, new Dictionary<string, string>())));

    private ObservedInstance Running(long incarnation, string version = "1.0.0") =>
        new(instance, incarnation, new InstanceState.Running(
            [],
            new InstanceBuild(Type, "sha", "digest", 1),
            JsonSerializer.SerializeToUtf8Bytes(new InstanceFacts(null, null, null, version), PoolPluginJson.Default.InstanceFacts),
            new InstanceHealth(InstanceHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch),
            incarnation));

    private static PoolObserved Observed(params ObservedInstance[] instances) => new("build", instances, ObservationStamps.Fixed);
}
