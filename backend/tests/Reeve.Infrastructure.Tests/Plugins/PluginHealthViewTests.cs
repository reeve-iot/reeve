using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Bootstrap;
using Reeve.Application.ReplicaStatus;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Tests.Plugins.Pools.Egress;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Cluster;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginPackaging.Declarations;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Tests.Shared;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginHealthViewTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 5, 21, 33, 0, TimeSpan.Zero);
    private static readonly PluginInstance Instance = new(Guid.NewGuid(), "reeve.virtual-devices", "Virtual devices", true, Now);
    private static readonly DateTimeOffset LastEnded = Now.AddMinutes(-5);

    private readonly IWorkloadInstanceRepository workloads = Substitute.For<IWorkloadInstanceRepository>();
    private readonly IAdapterSessionPresence sessions = Substitute.For<IAdapterSessionPresence>();
    private readonly IWorkloadPresenceStore presence = Substitute.For<IWorkloadPresenceStore>();
    private readonly IReplicaRosterReader roster = Substitute.For<IReplicaRosterReader>();
    private readonly Dictionary<string, ReplicaStatusReport> published = new(StringComparer.Ordinal);
    private readonly FakeTimeProvider time = new(Now);
    private HostStartMoment hostStart;
    private DefaultPoolLaunch launch = DefaultPoolLaunch.Child;
    private readonly IPoolReplicas replicas = Substitute.For<IPoolReplicas>();
    private readonly IPoolPresence poolPresence = Substitute.For<IPoolPresence>();
    private readonly FixedPoolAssignments assignments = new();
    private readonly Dictionary<string, IPluginFactory> factories = new(StringComparer.Ordinal);
    private readonly List<StandingPluginFault> standingFaults = [];
    private readonly FixedPoolAlertFacts poolFacts = new();
    private readonly HashSet<string> counted = new(StringComparer.Ordinal);

    public PluginHealthViewTests()
    {
        poolPresence.Of(Arg.Any<string>()).Returns(_ => new PoolPresence(null, LastEnded, true));
        hostStart = StartedHosts.StartedNow(time);
        poolFacts.ReaderStartedAtUtc = Now.AddMinutes(-10);
    }

    [Fact]
    public async Task Two_replicas_return_the_same_status_and_message_while_the_owners_live_report_has_moved_on()
    {
        Session(Workload(WorkloadInstanceState.Healthy), ownerReplica: "backend-0", AdapterSessionReading.Present);
        Publish("backend-0", PluginHealthStatus.Healthy, "Ready; 132 telemetry frame(s) ingested (last at 11:59:55).");
        Publish("backend-1", PluginHealthStatus.Healthy, "Ready; the host reports the simulator session on another replica.");

        var fromOwner = await ReadAsync("backend-0", PluginHealthStatus.Healthy, "Ready; 140 telemetry frame(s) ingested (last at 12:00:05).");
        var fromPeer = await ReadAsync("backend-1", PluginHealthStatus.Healthy, "Ready; the host reports the simulator session on another replica.");

        fromPeer.Should().Be(fromOwner);
        fromPeer.Should().Be(new ComposedPluginHealth(PluginHealthStatus.Healthy, "Ready; 132 telemetry frame(s) ingested (last at 11:59:55).", "backend-0", ReportedAtUtc: Now));
    }

    [Fact]
    public async Task A_peer_reconnecting_to_its_broker_does_not_override_the_session_owners_report()
    {
        Session(Workload(WorkloadInstanceState.Healthy), ownerReplica: "backend-1", AdapterSessionReading.Present);
        Publish("backend-0", PluginHealthStatus.Degraded, "Connecting to MQTT broker.");
        Publish("backend-1", PluginHealthStatus.Healthy, "Ready.");

        var health = await ReadAsync("backend-0", PluginHealthStatus.Degraded, "Connecting to MQTT broker.");

        health.Should().Be(new ComposedPluginHealth(PluginHealthStatus.Healthy, "Ready.", "backend-1", ReportedAtUtc: Now));
    }

    [Fact]
    public async Task A_peer_that_faulted_the_plugin_outranks_the_session_owners_healthy_report()
    {
        Session(Workload(WorkloadInstanceState.Healthy), ownerReplica: "backend-0", AdapterSessionReading.Present);
        Publish("backend-0", PluginHealthStatus.Healthy, "Ready.");
        Publish("backend-1", PluginHealthStatus.Faulted, "Assembly load failed.");

        var health = await ReadAsync("backend-0", PluginHealthStatus.Healthy, "Ready.");

        health.Should().Be(new ComposedPluginHealth(PluginHealthStatus.Faulted, "Assembly load failed.", "backend-1", ReportedAtUtc: Now));
    }

    [Theory]
    [InlineData(PluginHealthStatus.Unknown, PluginHealthStatus.Healthy, "b")]
    [InlineData(PluginHealthStatus.Healthy, PluginHealthStatus.Healthy, "a")]
    [InlineData(PluginHealthStatus.Healthy, PluginHealthStatus.Degraded, "b")]
    public void Without_a_session_owner_the_worst_report_is_picked_and_a_tie_goes_to_the_lowest_replica(
        PluginHealthStatus a, PluginHealthStatus b, string expected)
    {
        var reports = new Dictionary<string, PluginInstanceHealthStatus>(StringComparer.Ordinal)
        {
            ["b"] = new(Instance.Id, b.ToString(), null),
            ["a"] = new(Instance.Id, a.ToString(), null),
        };

        PluginHealthComposition.Pick(reports, sessionOwnerReplicaId: null).ReplicaId.Should().Be(expected);
    }

    [Fact]
    public void The_report_time_of_the_picked_replica_travels_with_the_pick()
    {
        var reports = new Dictionary<string, PluginInstanceHealthStatus>(StringComparer.Ordinal)
        {
            ["a"] = new(Instance.Id, PluginHealthStatus.Healthy.ToString(), null),
            ["b"] = new(Instance.Id, PluginHealthStatus.Degraded.ToString(), null),
        };
        var times = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal) { ["a"] = Now.AddSeconds(-30), ["b"] = Now.AddSeconds(-10) };

        PluginHealthComposition.Pick(reports, sessionOwnerReplicaId: null, times).ReportedAtUtc.Should().Be(Now.AddSeconds(-10));
        PluginHealthComposition.Pick(reports, sessionOwnerReplicaId: "a", times).ReportedAtUtc.Should().Be(Now.AddSeconds(-30));
        PluginHealthComposition.Pick(reports, sessionOwnerReplicaId: null).ReportedAtUtc.Should().BeNull();
    }

    [Fact]
    public async Task The_time_a_peer_published_its_report_travels_with_the_composed_health()
    {
        Session(Workload(WorkloadInstanceState.Healthy), ownerReplica: "backend-1", AdapterSessionReading.Present);
        published["backend-1"] = new ReplicaStatusReport("backend-1", "8.2.3", Now, false, null, true, [], [], true, [], null, null, Now.AddSeconds(-20), [],
            PluginHealth: [new PluginInstanceHealthStatus(Instance.Id, PluginHealthStatus.Healthy.ToString(), "Ready.")]);

        var health = await ReadAsync("backend-0", PluginHealthStatus.Degraded, "Connecting.");

        (health.ReplicaId, health.ReportedAtUtc).Should().Be(("backend-1", Now.AddSeconds(-20)));
    }

    [Fact]
    public async Task A_live_read_on_a_replica_that_is_not_clustered_carries_no_report_time()
    {
        Session(Workload(WorkloadInstanceState.Healthy), ownerReplica: null, AdapterSessionReading.Present);

        var health = (await View("reeve-0", PluginHealthStatus.Healthy, "Ready.", clustered: false).ReadAsync([Instance], CancellationToken.None))[Instance.Id];

        (health.ReplicaId, health.ReportedAtUtc).Should().Be(("reeve-0", null));
    }

    [Fact]
    public async Task A_health_a_workload_decided_names_no_replica_and_carries_no_report_time()
    {
        Session(Workload(WorkloadInstanceState.Failed, "Gone."), ownerReplica: null, AdapterSessionReading.Absent);
        Publish("backend-0", PluginHealthStatus.Healthy, "Ready.");

        var health = await ReadAsync("backend-0", PluginHealthStatus.Healthy, "Ready.");

        (health.ReplicaId, health.ReportedAtUtc).Should().Be((null, null));
    }

    [Fact]
    public async Task A_failed_workload_makes_a_healthy_plugin_unhealthy_with_the_redeploy_route_at_once()
    {
        var simulator = Workload(WorkloadInstanceState.Failed, "No Kubernetes workload object matches the instance label selector.");
        Session(simulator, ownerReplica: null, AdapterSessionReading.Absent);
        Publish("backend-0", PluginHealthStatus.Healthy, "Ready; no simulator session is connected on any replica right now.");

        var health = await ReadAsync("backend-0", PluginHealthStatus.Healthy, "Ready.");

        health.Status.Should().Be(PluginHealthStatus.Unhealthy);
        health.Cause.Should().Be(PluginHealthCause.Workload);
        health.ReplicaId.Should().BeNull("a workload decided it, not the plugin's report");
        health.SessionLost.Should().BeTrue();
        health.Message.Should().Contain("Workload 'simulator' is Failed: No Kubernetes workload object matches the instance label selector.")
            .And.Contain("deployment tab")
            .And.Contain("adapter session is not connected")
            .And.EndWith("Plugin: Ready; no simulator session is connected on any replica right now.");
    }

    [Fact]
    public async Task A_lost_session_makes_the_plugin_unhealthy_while_its_workload_still_reads_healthy()
    {
        Session(Workload(WorkloadInstanceState.Healthy), ownerReplica: null, AdapterSessionReading.Absent);
        Publish("backend-0", PluginHealthStatus.Healthy, "Ready.");

        var health = await ReadAsync("backend-0", PluginHealthStatus.Healthy, "Ready.");

        health.Status.Should().Be(PluginHealthStatus.Unhealthy);
        health.Cause.Should().Be(PluginHealthCause.Session);
        health.SessionLost.Should().BeTrue();
    }

    [Fact]
    public async Task Recovery_returns_the_plugins_own_healthy_report()
    {
        Session(Workload(WorkloadInstanceState.Healthy), ownerReplica: "backend-0", AdapterSessionReading.Present);
        Publish("backend-0", PluginHealthStatus.Healthy, "Ready.");

        var health = await ReadAsync("backend-0", PluginHealthStatus.Healthy, "Ready.");

        health.Should().Be(new ComposedPluginHealth(PluginHealthStatus.Healthy, "Ready.", "backend-0", ReportedAtUtc: Now));
    }

    [Fact]
    public async Task A_paused_optional_workload_beside_a_healthy_one_adds_nothing()
    {
        var simulator = Workload(WorkloadInstanceState.Healthy);
        var recorder = Workload(WorkloadInstanceState.Suspended, workloadId: "recorder");
        Rows(simulator, recorder);
        Publish("backend-0", PluginHealthStatus.Healthy, "Ready.");

        var health = await ReadAsync("backend-0", PluginHealthStatus.Healthy, "Ready.");

        health.Should().Be(new ComposedPluginHealth(PluginHealthStatus.Healthy, "Ready.", "backend-0", ReportedAtUtc: Now));
    }

    [Fact]
    public async Task Every_workload_suspended_reads_degraded()
    {
        Rows(Workload(WorkloadInstanceState.Suspended));
        Publish("backend-0", PluginHealthStatus.Healthy, "Ready.");

        var health = await ReadAsync("backend-0", PluginHealthStatus.Healthy, "Ready.");

        health.Status.Should().Be(PluginHealthStatus.Degraded);
        health.Message.Should().StartWith("All of its workloads are suspended.");
    }

    [Theory]
    [InlineData(WorkloadInstanceState.Deploying, PluginHealthStatus.Healthy)]
    [InlineData(WorkloadInstanceState.Switching, PluginHealthStatus.Healthy)]
    [InlineData(WorkloadInstanceState.PendingConfiguration, PluginHealthStatus.NotConfigured)]
    [InlineData(WorkloadInstanceState.AdoptionPending, PluginHealthStatus.NotConfigured)]
    public async Task A_session_workload_still_coming_up_or_waiting_for_the_operator_is_never_read_as_unreachable(
        WorkloadInstanceState state, PluginHealthStatus expected)
    {
        Session(Workload(state), ownerReplica: null, AdapterSessionReading.Absent);
        Publish("backend-0", PluginHealthStatus.Healthy, "Ready.");

        var health = await ReadAsync("backend-0", PluginHealthStatus.Healthy, "Ready.");

        health.Status.Should().Be(expected);
        health.SessionLost.Should().BeFalse();
        health.Message.Should().Contain("Workload 'simulator'").And.NotContain("cannot be reached");
    }

    [Fact]
    public async Task A_just_enabled_instance_no_replica_reports_yet_reads_unknown_not_unhealthy()
    {
        Session(Workload(WorkloadInstanceState.Healthy), ownerReplica: null, AdapterSessionReading.Absent);

        var health = await ReadAsync("backend-0", PluginHealthStatus.Unknown, "Instance is not running.");

        health.Status.Should().Be(PluginHealthStatus.Unknown);
        health.Message.Should().Be(PluginHealthComposition.NoReportMessage);
        health.SessionLost.Should().BeFalse();
    }

    [Fact]
    public async Task An_instance_no_replica_runs_past_the_first_report_grace_has_lost_its_session()
    {
        Session(Workload(WorkloadInstanceState.Healthy), ownerReplica: null, AdapterSessionReading.Absent);
        time.Advance(PluginHealthView.FirstReportGrace);

        var health = await ReadAsync("backend-0", PluginHealthStatus.Unknown, "Instance is not running.");

        health.Status.Should().Be(PluginHealthStatus.Unhealthy);
        health.Cause.Should().Be(PluginHealthCause.Session);
        health.SessionLost.Should().BeTrue();
    }

    [Fact]
    public async Task A_plugin_that_reports_unknown_everywhere_does_not_excuse_its_lost_session()
    {
        Session(Workload(WorkloadInstanceState.Healthy), ownerReplica: null, AdapterSessionReading.Absent);
        Publish("backend-0", PluginHealthStatus.Unknown, "No verdict.");
        Publish("backend-1", PluginHealthStatus.Unknown, "No verdict.");

        var health = await ReadAsync("backend-0", PluginHealthStatus.Unknown, "No verdict.");

        health.Status.Should().Be(PluginHealthStatus.Unhealthy);
        health.Cause.Should().Be(PluginHealthCause.Session);
        health.SessionLost.Should().BeTrue();
    }

    [Fact]
    public async Task A_single_node_that_does_not_run_the_instance_yet_has_no_report_rather_than_an_unknown_one()
    {
        Session(Workload(WorkloadInstanceState.Healthy), ownerReplica: null, AdapterSessionReading.Absent);

        var health = (await View("reeve-0", PluginHealthStatus.Unknown, "Instance is not running.", clustered: false).ReadAsync([Instance], CancellationToken.None))[Instance.Id];

        health.Should().Be(new ComposedPluginHealth(PluginHealthStatus.Unknown, PluginHealthComposition.NoReportMessage, null));
    }

    [Fact]
    public async Task A_presence_fault_reads_as_no_finding_rather_than_a_lost_session()
    {
        var simulator = Workload(WorkloadInstanceState.Healthy);
        Rows(simulator);
        sessions.ReadRowsAsync(Arg.Any<IReadOnlyList<WorkloadInstance>>(), Arg.Any<CancellationToken>()).ThrowsAsync(new TimeoutException("redis"));
        presence.TryGetAsync(simulator.Id, Arg.Any<CancellationToken>()).ThrowsAsync(new TimeoutException("redis"));
        Publish("backend-0", PluginHealthStatus.Healthy, "Ready.");

        var health = await ReadAsync("backend-0", PluginHealthStatus.Healthy, "Ready.");

        health.Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task A_disabled_instance_reads_the_same_on_every_replica_without_any_workload_read()
    {
        var disabled = new PluginInstance(Guid.NewGuid(), "reeve.virtual-devices", "Off", false, Now);

        var health = (await View("backend-0", PluginHealthStatus.Healthy, "Still stopping.", clustered: true).ReadAsync([disabled], CancellationToken.None))[disabled.Id];

        health.Should().Be(new ComposedPluginHealth(PluginHealthStatus.Unknown, PluginHealthView.DisabledMessage, null));
        await workloads.DidNotReceiveWithAnyArgs().ListByPluginInstanceAsync(default, default);
    }

    [Fact]
    public async Task A_single_node_answers_with_its_live_report_and_reads_no_roster()
    {
        Session(Workload(WorkloadInstanceState.Healthy), ownerReplica: "reeve-0", AdapterSessionReading.Present);

        var health = (await View("reeve-0", PluginHealthStatus.Healthy, "Ready; 3 frames.", clustered: false).ReadAsync([Instance], CancellationToken.None))[Instance.Id];

        health.Should().Be(new ComposedPluginHealth(PluginHealthStatus.Healthy, "Ready; 3 frames.", "reeve-0"));
        await roster.DidNotReceiveWithAnyArgs().ReadAsync(default);
    }

    [Fact]
    public async Task Many_instances_cost_one_workload_row_read()
    {
        var second = new PluginInstance(Guid.NewGuid(), "reeve.zigbee", "Zigbee", true, Now);
        workloads.ListAllAsync(Arg.Any<CancellationToken>()).Returns([Workload(WorkloadInstanceState.Healthy)]);
        sessions.ReadRowsAsync(Arg.Any<IReadOnlyList<WorkloadInstance>>(), Arg.Any<CancellationToken>())
            .Returns(call => new AdapterSessionRead(AdapterSessionReading.Present, call.Arg<IReadOnlyList<WorkloadInstance>>()));

        var health = await View("backend-0", PluginHealthStatus.Healthy, "Ready.", clustered: true).ReadAsync([Instance, second], CancellationToken.None);

        health.Should().ContainKeys(Instance.Id, second.Id);
        await workloads.Received(1).ListAllAsync(Arg.Any<CancellationToken>());
        await workloads.DidNotReceiveWithAnyArgs().ListByPluginInstanceAsync(default, default);
        await roster.Received(1).ReadAsync(Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(PluginHealthStatus.Faulted)]
    [InlineData(PluginHealthStatus.Unhealthy)]
    [InlineData(PluginHealthStatus.Unknown)]
    public async Task A_pooled_instance_whose_pool_has_no_replica_reads_the_pool_as_its_cause_whatever_the_plugin_reports(PluginHealthStatus own)
    {
        RegisterPooledType();
        Session(Workload(WorkloadInstanceState.Healthy), ownerReplica: "reeve-0", AdapterSessionReading.Present);

        var health = await ReadLiveAsync(own, "Whatever the plugin says.");

        health.Should().Be(new ComposedPluginHealth(
            PluginHealthStatus.Faulted, "The pool 'default' that runs this plugin is not running.", null, PluginHealthCause.Pool));
    }

    [Fact]
    public async Task A_pooled_instance_assigned_to_another_pool_names_that_pool_when_only_the_default_pool_is_published()
    {
        RegisterPooledType();
        assignments.Assign(Instance.PluginTypeId, "garage");
        PublishPool(PoolIds.Default);
        Session(Workload(WorkloadInstanceState.Healthy), ownerReplica: "reeve-0", AdapterSessionReading.Present);

        var health = await ReadLiveAsync(PluginHealthStatus.Unhealthy, "Unreachable.");

        health.Cause.Should().Be(PluginHealthCause.Pool);
        health.Message.Should().Be("The pool 'garage' that runs this plugin is not connected. Its last session ended at 2026-11-05 21:28:00Z.");
    }

    [Fact]
    public async Task An_instance_of_a_pool_that_connects_from_outside_reads_faulted_pool_and_not_connected_with_the_time()
    {
        RegisterPooledType();
        assignments.Assign(Instance.PluginTypeId, "garage");
        poolPresence.Of("garage").Returns(new PoolPresence(null, Now.AddSeconds(-90), true));
        Session(Workload(WorkloadInstanceState.Healthy), ownerReplica: "reeve-0", AdapterSessionReading.Present);

        var health = await ReadLiveAsync(PluginHealthStatus.Healthy, "Fine until now.");
        var faulted = await ReadLiveAsync(PluginHealthStatus.Faulted, "The pool 'garage' that runs this plugin is not connected.");

        health.Should().Be(new ComposedPluginHealth(PluginHealthStatus.Healthy, "Fine until now.", "reeve-0"));
        faulted.Should().Be(new ComposedPluginHealth(
            PluginHealthStatus.Faulted,
            "The pool 'garage' that runs this plugin is not connected. Its last session ended at 2026-11-05 21:31:30Z.",
            null,
            PluginHealthCause.Pool));
    }

    [Fact]
    public async Task A_pool_not_published_since_the_boot_is_not_reported_before_the_pool_comes_up_bound()
    {
        const string poolId = PoolIds.Default;
        RegisterPooledType();
        assignments.Assign(Instance.PluginTypeId, poolId);
        poolPresence.Of(poolId).Returns(new PoolPresence(null, Now, false));
        Session(Workload(WorkloadInstanceState.Healthy), ownerReplica: "reeve-0", AdapterSessionReading.Present);
        time.Advance(PooledPlugin.PoolComesUp - TimeSpan.FromSeconds(1));

        var health = await ReadLiveAsync(PluginHealthStatus.Unknown, "Nothing reported yet.");

        health.Status.Should().Be(PluginHealthStatus.Unknown);
        health.Cause.Should().NotBe(PluginHealthCause.Pool);
    }

    [Fact]
    public async Task A_pool_that_connects_from_outside_and_never_connected_is_not_shown_as_absent_inside_the_first_dial_window()
    {
        RegisterPooledType();
        assignments.Assign(Instance.PluginTypeId, "garage");
        poolPresence.Of("garage").Returns(new PoolPresence(null, Now, false));
        Session(Workload(WorkloadInstanceState.Healthy), ownerReplica: "reeve-0", AdapterSessionReading.Present);
        time.Advance(PooledPlugin.FirstDialWindow - TimeSpan.FromSeconds(1));

        var health = await ReadLiveAsync(PluginHealthStatus.Unknown, "Nothing reported yet.");

        health.Status.Should().Be(PluginHealthStatus.Unknown);
        health.Cause.Should().NotBe(PluginHealthCause.Pool);
    }

    [Fact]
    public async Task A_default_pool_that_connects_and_never_connected_is_not_shown_as_absent_inside_the_first_dial_window()
    {
        launch = DefaultPoolLaunch.None;
        RegisterPooledType();
        assignments.Assign(Instance.PluginTypeId, PoolIds.Default);
        poolPresence.Of(PoolIds.Default).Returns(new PoolPresence(null, Now, false));
        Session(Workload(WorkloadInstanceState.Healthy), ownerReplica: "reeve-0", AdapterSessionReading.Present);
        time.Advance(PooledPlugin.FirstDialWindow - TimeSpan.FromSeconds(1));

        var health = await ReadLiveAsync(PluginHealthStatus.Unknown, "Nothing reported yet.");

        health.Status.Should().Be(PluginHealthStatus.Unknown);
        health.Cause.Should().NotBe(PluginHealthCause.Pool);
    }

    [Fact]
    public async Task A_default_pool_that_connects_and_never_connected_is_reported_once_the_first_dial_window_has_passed()
    {
        launch = DefaultPoolLaunch.None;
        RegisterPooledType();
        assignments.Assign(Instance.PluginTypeId, PoolIds.Default);
        poolPresence.Of(PoolIds.Default).Returns(new PoolPresence(null, Now, false));
        Session(Workload(WorkloadInstanceState.Healthy), ownerReplica: "reeve-0", AdapterSessionReading.Present);
        time.Advance(PooledPlugin.FirstDialWindow);

        var health = await ReadLiveAsync(PluginHealthStatus.Unknown, "Nothing reported yet.");

        health.Should().Be(new ComposedPluginHealth(
            PluginHealthStatus.Faulted,
            "The pool 'default' that runs this plugin is not connected. It has not connected since the backend started.",
            null,
            PluginHealthCause.Pool));
    }

    [Fact]
    public async Task A_pool_that_connects_from_outside_is_not_shown_as_absent_before_the_host_has_started()
    {
        hostStart = StartedHosts.NotStarted(time);
        RegisterPooledType();
        assignments.Assign(Instance.PluginTypeId, "garage");
        poolPresence.Of("garage").Returns(new PoolPresence(null, Now, false));
        Session(Workload(WorkloadInstanceState.Healthy), ownerReplica: "reeve-0", AdapterSessionReading.Present);
        time.Advance(PooledPlugin.FirstDialWindow * 10);

        var health = await ReadLiveAsync(PluginHealthStatus.Unknown, "Nothing reported yet.");

        health.Status.Should().Be(PluginHealthStatus.Unknown);
        health.Cause.Should().NotBe(PluginHealthCause.Pool);
    }

    [Theory]
    [InlineData("default", "The pool 'default' that runs this plugin is not running.")]
    [InlineData("garage", "The pool 'garage' that runs this plugin is not connected. It has not connected since the backend started.")]
    public async Task After_the_bound_a_pool_never_published_is_reported(string poolId, string text)
    {
        var bound = poolId == PoolIds.Default ? PooledPlugin.PoolComesUp : PooledPlugin.FirstDialWindow;
        RegisterPooledType();
        assignments.Assign(Instance.PluginTypeId, poolId);
        poolPresence.Of(poolId).Returns(new PoolPresence(null, Now, false));
        Session(Workload(WorkloadInstanceState.Healthy), ownerReplica: "reeve-0", AdapterSessionReading.Present);
        time.Advance(bound);

        var health = await ReadLiveAsync(PluginHealthStatus.Unknown, "Nothing reported yet.");

        health.Should().Be(new ComposedPluginHealth(PluginHealthStatus.Faulted, text, null, PluginHealthCause.Pool));
    }

    [Theory]
    [InlineData("default")]
    [InlineData("garage")]
    public async Task A_pool_that_was_published_and_lost_is_reported_at_once(string poolId)
    {
        RegisterPooledType();
        assignments.Assign(Instance.PluginTypeId, poolId);
        poolPresence.Of(poolId).Returns(new PoolPresence(null, Now, true));
        Session(Workload(WorkloadInstanceState.Healthy), ownerReplica: "reeve-0", AdapterSessionReading.Present);

        var health = await ReadLiveAsync(PluginHealthStatus.Unknown, "Nothing reported yet.");

        health.Status.Should().Be(PluginHealthStatus.Faulted);
        health.Cause.Should().Be(PluginHealthCause.Pool);
    }

    [Fact]
    public async Task A_failed_workload_of_an_instance_whose_pool_is_down_reads_the_pool_not_the_workload()
    {
        RegisterPooledType();
        Session(Workload(WorkloadInstanceState.Failed, "No object matches."), ownerReplica: null, AdapterSessionReading.Absent);

        var health = await ReadLiveAsync(PluginHealthStatus.Faulted, "The pool process that ran this plugin is not running.");

        health.Status.Should().Be(PluginHealthStatus.Faulted);
        health.Cause.Should().Be(PluginHealthCause.Pool);
        health.Message.Should().Be("The pool 'default' that runs this plugin is not running.");
        health.ReplicaId.Should().BeNull();
    }

    [Fact]
    public async Task A_wasm_instance_is_never_read_as_a_pool_cause_whatever_the_pools_hold()
    {
        factories[Instance.PluginTypeId] = Substitute.For<IPluginFactory>();
        Session(Workload(WorkloadInstanceState.Healthy), ownerReplica: "reeve-0", AdapterSessionReading.Present);

        var health = await ReadLiveAsync(PluginHealthStatus.Faulted, "Assembly load failed.");

        health.Should().Be(new ComposedPluginHealth(PluginHealthStatus.Faulted, "Assembly load failed.", "reeve-0"));
    }

    [Fact]
    public async Task A_pooled_instance_whose_pool_is_published_keeps_the_plugins_own_unhealthy_report()
    {
        RegisterPooledType();
        PublishPool(PoolIds.Default);
        Session(Workload(WorkloadInstanceState.Healthy), ownerReplica: "reeve-0", AdapterSessionReading.Present);

        var health = await ReadLiveAsync(PluginHealthStatus.Unhealthy, "Broker refused the login.");

        health.Should().Be(new ComposedPluginHealth(PluginHealthStatus.Unhealthy, "Broker refused the login.", "reeve-0"));
    }

    [Fact]
    public async Task A_pooled_instance_whose_pool_is_down_here_keeps_the_report_a_peer_published()
    {
        RegisterPooledType();
        Session(Workload(WorkloadInstanceState.Healthy), ownerReplica: "backend-1", AdapterSessionReading.Present);
        Publish("backend-1", PluginHealthStatus.Faulted, "The pool process that ran this plugin is not running.");

        var health = await ReadAsync("backend-0", PluginHealthStatus.Faulted, "The pool process that ran this plugin is not running.");

        health.Should().Be(new ComposedPluginHealth(PluginHealthStatus.Faulted, "The pool process that ran this plugin is not running.", "backend-1", ReportedAtUtc: Now));
    }

    [Fact]
    public async Task An_instance_with_a_fault_of_its_own_in_a_pool_that_connects_from_outside_and_is_away_keeps_its_own_cause()
    {
        RegisterPooledType();
        assignments.Assign(Instance.PluginTypeId, "garage");
        standingFaults.Add(new StandingPluginFault(Instance.Id, Instance.PluginTypeId, "sdk_too_old: update the plugin.", null));
        Session(Workload(WorkloadInstanceState.Healthy), ownerReplica: "reeve-0", AdapterSessionReading.Present);

        var health = await ReadLiveAsync(PluginHealthStatus.Faulted, "sdk_too_old: update the plugin.");

        health.Should().Be(new ComposedPluginHealth(PluginHealthStatus.Faulted, "sdk_too_old: update the plugin.", "reeve-0"));
    }

    [Fact]
    public async Task An_instance_whose_fault_carries_the_pool_that_is_away_has_the_cause_Pool()
    {
        RegisterPooledType();
        assignments.Assign(Instance.PluginTypeId, "garage");
        standingFaults.Add(new StandingPluginFault(Instance.Id, Instance.PluginTypeId, "not connected (pool_not_running)", "garage"));
        Session(Workload(WorkloadInstanceState.Healthy), ownerReplica: "reeve-0", AdapterSessionReading.Present);

        var health = await ReadLiveAsync(PluginHealthStatus.Faulted, "not connected (pool_not_running)");

        health.Cause.Should().Be(PluginHealthCause.Pool);
        health.Message.Should().Be("The pool 'garage' that runs this plugin is not connected. Its last session ended at 2026-11-05 21:28:00Z.");
    }

    [Fact]
    public async Task An_instance_with_a_fault_of_its_own_in_the_default_pool_that_is_not_running_keeps_its_own_cause()
    {
        RegisterPooledType();
        standingFaults.Add(new StandingPluginFault(Instance.Id, Instance.PluginTypeId, "sdk_too_old: update the plugin.", null));
        Session(Workload(WorkloadInstanceState.Healthy), ownerReplica: "reeve-0", AdapterSessionReading.Present);

        var health = await ReadLiveAsync(PluginHealthStatus.Faulted, "sdk_too_old: update the plugin.");

        health.Should().Be(new ComposedPluginHealth(PluginHealthStatus.Faulted, "sdk_too_old: update the plugin.", "reeve-0"));
    }

    [Fact]
    public async Task An_instance_whose_fault_carries_the_default_pool_that_is_not_running_has_the_cause_Pool()
    {
        RegisterPooledType();
        standingFaults.Add(new StandingPluginFault(Instance.Id, Instance.PluginTypeId, "not running (pool_not_running)", "default"));
        Session(Workload(WorkloadInstanceState.Healthy), ownerReplica: "reeve-0", AdapterSessionReading.Present);

        var health = await ReadLiveAsync(PluginHealthStatus.Faulted, "not running (pool_not_running)");

        health.Should().Be(new ComposedPluginHealth(
            PluginHealthStatus.Faulted, "The pool 'default' that runs this plugin is not running.", null, PluginHealthCause.Pool));
    }

    [Fact]
    public async Task An_instance_whose_fault_carries_another_pool_than_its_own_keeps_its_own_cause_in_the_default_pool_that_is_not_running()
    {
        RegisterPooledType();
        standingFaults.Add(new StandingPluginFault(Instance.Id, Instance.PluginTypeId, "not connected (pool_not_running)", "garage"));
        Session(Workload(WorkloadInstanceState.Healthy), ownerReplica: "reeve-0", AdapterSessionReading.Present);

        var health = await ReadLiveAsync(PluginHealthStatus.Faulted, "not connected (pool_not_running)");

        health.Should().Be(new ComposedPluginHealth(PluginHealthStatus.Faulted, "not connected (pool_not_running)", "reeve-0"));
    }

    private void RegisterPooledType()
    {
        assignments.Assign(Instance.PluginTypeId, PoolIds.Default);
        var descriptor = new PluginTypeDescriptor(
            Instance.PluginTypeId,
            new PluginFactoryDescriptor("Fixture", "A fixture", PluginCategory.InputOutput, [], [], [], [], [], false),
            new PluginPartsDescriptor([], [], []));
        factories[Instance.PluginTypeId] = PooledFactories.Of(
            descriptor,
            PoolFixtureAssemblies.PathOf("PluginForPool"),
            replicas,
            new PoolCalls(() => replicas, TestPoolLaunches.Child()),
            new PooledBindings(),
            TimeProvider.System,
            PooledEgressParts.WithoutGates,
            NullLoggerFactory.Instance,
            TimeSpan.FromSeconds(3),
            PooledTestBudgets.Defaults,
            new PooledHandles(TimeProvider.System, NullLogger<PooledHandles>.Instance),
            10_000,
            assignments: assignments);
    }

    private void PublishPool(string poolId) =>
        poolPresence.Of(poolId).Returns(new PoolPresence(
            new PoolReplica(poolId, PoolReplicaId.New(), Environment.ProcessId, Substitute.For<IPoolCaller>(), CancellationToken.None), Now, true));

    private async Task<ComposedPluginHealth> ReadLiveAsync(PluginHealthStatus own, string ownMessage) =>
        (await View("reeve-0", own, ownMessage, clustered: false).ReadAsync([Instance], CancellationToken.None))[Instance.Id];

    private void ConnectingPool(string poolId, int required = 1) => poolFacts.Pools.Add(new ConnectingPoolFact(poolId, null, required, 1));

    [Fact]
    public async Task A_pooled_instance_of_a_pool_no_counted_replica_hosts_reads_the_pool_as_its_cause_on_a_cluster()
    {
        RegisterPooledType();
        assignments.Assign(Instance.PluginTypeId, "garage");
        ConnectingPool("garage");
        Session(Workload(WorkloadInstanceState.Healthy), ownerReplica: null, AdapterSessionReading.Present);

        var health = await ReadAsync("backend-0", PluginHealthStatus.Unknown, "Nothing reported.");

        health.Should().Be(new ComposedPluginHealth(
            PluginHealthStatus.Faulted, "The pool 'garage' that runs this plugin is not connected. No replica hosts it now.", null, PluginHealthCause.Pool));
    }

    [Fact]
    public async Task A_pool_that_requires_no_process_still_reads_as_the_cause_of_its_instances_health()
    {
        RegisterPooledType();
        assignments.Assign(Instance.PluginTypeId, "garage");
        ConnectingPool("garage", required: 0);
        Session(Workload(WorkloadInstanceState.Healthy), ownerReplica: null, AdapterSessionReading.Present);

        var health = await ReadAsync("backend-0", PluginHealthStatus.Unknown, "Nothing reported.");

        health.Cause.Should().Be(PluginHealthCause.Pool);
    }

    [Fact]
    public async Task A_pooled_instance_whose_pool_a_counted_peer_hosts_keeps_the_report_that_peer_published()
    {
        RegisterPooledType();
        assignments.Assign(Instance.PluginTypeId, "garage");
        ConnectingPool("garage");
        counted.Add("backend-1");
        published["backend-1"] = new ReplicaStatusReport("backend-1", "8.2.3", Now, false, null, true, [], [], true, [], null, null, Now, [],
            PluginHealth: [new PluginInstanceHealthStatus(Instance.Id, PluginHealthStatus.Unhealthy.ToString(), "Broker refused the login.")],
            HostedPools: [new HostedPoolStatus("garage", Guid.NewGuid(), Now, "8.2.3", [])]);
        Session(Workload(WorkloadInstanceState.Healthy), ownerReplica: "backend-1", AdapterSessionReading.Present);

        var health = await ReadAsync("backend-0", PluginHealthStatus.Unknown, "Nothing reported.");

        health.Should().Be(new ComposedPluginHealth(PluginHealthStatus.Unhealthy, "Broker refused the login.", "backend-1", ReportedAtUtc: Now));
    }

    [Fact]
    public async Task A_pooled_instance_whose_pool_the_reading_replica_hosts_keeps_the_plugins_own_report_on_a_cluster()
    {
        RegisterPooledType();
        assignments.Assign(Instance.PluginTypeId, "garage");
        ConnectingPool("garage");
        poolFacts.HostedHere.Add("garage");
        Publish("backend-0", PluginHealthStatus.Unhealthy, "Broker refused the login.");
        Session(Workload(WorkloadInstanceState.Healthy), ownerReplica: "backend-0", AdapterSessionReading.Present);

        var health = await ReadAsync("backend-0", PluginHealthStatus.Unknown, "Nothing reported.");

        health.Should().Be(new ComposedPluginHealth(PluginHealthStatus.Unhealthy, "Broker refused the login.", "backend-0", ReportedAtUtc: Now));
    }

    [Fact]
    public async Task A_pool_within_its_first_dial_window_is_not_the_cause_on_a_cluster()
    {
        RegisterPooledType();
        assignments.Assign(Instance.PluginTypeId, "garage");
        ConnectingPool("garage");
        poolFacts.ReaderStartedAtUtc = Now.AddSeconds(-30);
        Session(Workload(WorkloadInstanceState.Healthy), ownerReplica: null, AdapterSessionReading.Present);

        var health = await ReadAsync("backend-0", PluginHealthStatus.Unknown, "Nothing reported.");

        health.Cause.Should().NotBe(PluginHealthCause.Pool);
    }

    [Fact]
    public async Task A_cluster_whose_pool_facts_cannot_be_read_reads_the_published_reports_without_a_pool_cause()
    {
        RegisterPooledType();
        assignments.Assign(Instance.PluginTypeId, "garage");
        ConnectingPool("garage");
        poolFacts.Unreadable = true;
        Session(Workload(WorkloadInstanceState.Healthy), ownerReplica: null, AdapterSessionReading.Present);

        var health = await ReadAsync("backend-0", PluginHealthStatus.Unknown, "Nothing reported.");

        health.Cause.Should().NotBe(PluginHealthCause.Pool);
    }

    [Fact]
    public async Task An_unclustered_backend_reads_no_pool_facts()
    {
        RegisterPooledType();
        PublishPool(PoolIds.Default);
        Session(Workload(WorkloadInstanceState.Healthy), ownerReplica: "reeve-0", AdapterSessionReading.Present);

        await ReadLiveAsync(PluginHealthStatus.Healthy, "Fine.");

        poolFacts.Reads.Should().Be(0);
    }

    private static WorkloadInstance Workload(WorkloadInstanceState state, string? message = null, string workloadId = "simulator")
    {
        var row = WorkloadInstance.Create(Guid.NewGuid(), Instance.Id, Instance.PluginTypeId, workloadId, Now);
        if (state == WorkloadInstanceState.PendingConfiguration)
            return row;
        if (state == WorkloadInstanceState.AdoptionPending)
        {
            row.TransitionTo(state, WorkloadStateReason.Provisioning, null, Now);
            return row;
        }
        row.TransitionTo(WorkloadInstanceState.Deploying, WorkloadStateReason.Provisioning, null, Now);
        if (state == WorkloadInstanceState.Deploying)
            return row;
        if (state == WorkloadInstanceState.Switching)
            row.TransitionTo(WorkloadInstanceState.Healthy, WorkloadStateReason.HealthLost, null, Now);
        row.TransitionTo(state, WorkloadStateReason.HealthLost, message, Now);
        return row;
    }

    private void Rows(params WorkloadInstance[] rows)
    {
        workloads.ListByPluginInstanceAsync(Instance.Id, Arg.Any<CancellationToken>()).Returns(rows);
        sessions.ReadRowsAsync(Arg.Any<IReadOnlyList<WorkloadInstance>>(), Arg.Any<CancellationToken>())
            .Returns(new AdapterSessionRead(AdapterSessionReading.NotSessionInstance, []));
    }

    private void Session(WorkloadInstance row, string? ownerReplica, AdapterSessionReading reading)
    {
        workloads.ListByPluginInstanceAsync(Instance.Id, Arg.Any<CancellationToken>()).Returns([row]);
        sessions.ReadRowsAsync(Arg.Any<IReadOnlyList<WorkloadInstance>>(), Arg.Any<CancellationToken>())
            .Returns(new AdapterSessionRead(reading, [row]));
        presence.TryGetAsync(row.Id, Arg.Any<CancellationToken>()).Returns(ownerReplica is null ? null
            : new WorkloadPresenceEntry(row.Id, ownerReplica, Guid.NewGuid(), "spec", "1.0", null, "1", "1", Now, Now, 15));
    }

    private void Publish(string replicaId, PluginHealthStatus status, string message) =>
        published[replicaId] = new ReplicaStatusReport(replicaId, "8.2.3", Now, false, null, true, [], [], true, [], null, null, Now, [],
            PluginHealth: [new PluginInstanceHealthStatus(Instance.Id, status.ToString(), message)]);

    private async Task<ComposedPluginHealth> ReadAsync(string replicaId, PluginHealthStatus own, string ownMessage) =>
        (await View(replicaId, own, ownMessage, clustered: true).ReadAsync([Instance], CancellationToken.None))[Instance.Id];

    private PluginHealthView View(string replicaId, PluginHealthStatus own, string ownMessage, bool clustered)
    {
        var plugins = Substitute.For<IPluginFaultSnapshot>();
        plugins.StandingFaults().Returns(_ => standingFaults.ToArray());
        plugins.HealthOfAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).Returns(call =>
            own == PluginHealthStatus.Unknown
                ? []
                : call.Arg<IReadOnlyCollection<Guid>>().Select(id => new PluginInstanceHealthStatus(id, own.ToString(), ownMessage)).ToArray());
        var coordination = Substitute.For<IOwnershipCoordinationMode>();
        coordination.IsClustered.Returns(clustered);
        roster.ReadAsync(Arg.Any<CancellationToken>()).Returns(_ => ReplicaRoster.Compose(replicaId, true, [],
            published.Keys.Append(replicaId).Distinct().Select(id => new ReplicaMember(id, "8.2.3", Now)).ToArray(),
            new Dictionary<string, ReplicaStatusReport>(published, StringComparer.Ordinal), Now, TimeSpan.FromMinutes(15), hostCounted: counted));
        var launches = TestPoolLaunches.Of(launch);
        return new PluginHealthView(plugins, new ReplicaIdentity(replicaId), coordination, roster, workloads, sessions, presence, time,
            new PoolAbsenceRule(new PluginRegistry(factories, new DiscoveryMatcherIndex([])), assignments, poolPresence, time, hostStart, launches), new PoolFailures(launches), poolFacts, NullLogger<PluginHealthView>.Instance);
    }
}
