using System.Collections.Frozen;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Orleans;
using Orleans.Runtime;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Envelope;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Grains.Supervision;
using Reeve.PluginHost.Lifecycle;
using Reeve.PluginHost.Supervision;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Envelope;

public sealed class PoolSupervisionClusterTests : IAsyncLifetime
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(90);
    private static readonly byte[] Drained = [9, 8, 7, 6];

    private readonly FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
    private readonly ScriptedInstanceRuntime runtime = new();
    private readonly ScriptedInstanceSpecs specs = new();

    private EnvelopeCluster cluster = null!;
    private IClusterClient client = null!;
    private IPoolSupervisorGrain supervisor = null!;

    public async ValueTask InitializeAsync()
    {
        cluster = await EnvelopeCluster.StartAsync(ServeHealth, _ => { }, lifecycle: new PoolLifecycle(runtime, specs, "build-1"), runtimeClock: clock);
        client = await cluster.ClientAsync();
        supervisor = client.GetGrain<IPoolSupervisorGrain>(EnvelopeCluster.PoolId);
    }

    public async ValueTask DisposeAsync() => await cluster.DisposeAsync();

    private void ServeHealth(PoolHandlerRegistry handlers) =>
        handlers.Handle(LifecycleTargets.Health, PoolPluginJson.Default.InstanceRef, PoolPluginJson.Default.PluginHealthReport, (request, _, token) => runtime.HealthAsync(request.InstanceId, token));

    private static InstanceBuild Build(long version) => new("fixture.plugin", "sha", null, version);

    private static DesiredInstances Set(long generation, params (Guid Id, long Version)[] instances) =>
        new(generation, [.. instances.Select(instance => new DesiredInstance(instance.Id, Build(instance.Version)))]);

    private async Task<OperatorAnswer> Op(Guid id, InstanceOperation operation) =>
        await supervisor.Operate(id, operation, 0).WaitAsync(Guard);

    private Task<OperatorAnswer> Settled(Guid id) => Op(id, new InstanceOperation.Start());

    private async Task FailedAttemptAsync(int attempt, Func<Task> trigger)
    {
        runtime.Hold("create");
        await trigger();
        await runtime.Reached("create", attempt).WaitAsync(Guard);
        runtime.Let("create");
        await cluster.Storage.WhenWritten("supervisor", bytes => Text(bytes).Contains($"\"Attempts\":{attempt}", StringComparison.Ordinal)).WaitAsync(Guard);
    }

    private static string Text(byte[] bytes) => Encoding.UTF8.GetString(bytes);

    private static InstanceState StateOf(PoolObserved observed, Guid id) => observed.Instances.Single(instance => instance.InstanceId == id).State;

    private static bool Holds(byte[] bytes, byte[] needle) => bytes.AsSpan().IndexOf(needle) >= 0;

    [Fact]
    public async Task An_instance_the_pool_lost_with_its_silo_is_started_again_by_the_next_ensure_of_a_new_silo_on_the_same_storage()
    {
        var id = Guid.NewGuid();
        await supervisor.Ensure(Set(1, (id, 1))).WaitAsync(Guard);
        (await Settled(id)).Should().BeOfType<OperatorAnswer.Accepted>();
        StateOf(await supervisor.Ensure(Set(1, (id, 1))).WaitAsync(Guard), id).Should().BeOfType<InstanceState.Running>();
        var survivor = new ScriptedInstanceRuntime();

        await cluster.RestartSiloAsync(new PoolLifecycle(survivor, new ScriptedInstanceSpecs(), "build-1"));
        var observed = await supervisor.Ensure(Set(1, (id, 1))).WaitAsync(Guard);
        (await Settled(id)).Should().BeOfType<OperatorAnswer.Accepted>();
        var again = await supervisor.Ensure(Set(1, (id, 1))).WaitAsync(Guard);

        survivor.Steps(id).Should().Contain("create").And.Contain("start");
        StateOf(again, id).Should().BeOfType<InstanceState.Running>();
        observed.Instances.Should().ContainSingle(instance => instance.InstanceId == id);
    }

    [Fact]
    public async Task An_observe_answers_what_the_supervisor_holds_and_changes_nothing()
    {
        var id = Guid.NewGuid();
        runtime.Hold("create");
        var ensured = await supervisor.Ensure(Set(3, (id, 1))).WaitAsync(Guard);

        var observed = await supervisor.Observe().WaitAsync(Guard);
        var again = await supervisor.Observe().WaitAsync(Guard);

        observed.Generation.Should().Be(3);
        StateOf(observed, id).Should().BeOfType<InstanceState.Starting>();
        again.Should().BeEquivalentTo(observed);
        ensured.Generation.Should().Be(observed.Generation);
        runtime.Let("create");
    }

    [Fact]
    public async Task An_ensure_starts_the_listed_instances_without_waiting_for_them_and_observes_them_running()
    {
        var id = Guid.NewGuid();
        runtime.Hold("create");

        var first = await supervisor.Ensure(Set(1, (id, 1))).WaitAsync(Guard);
        StateOf(first, id).Should().BeOfType<InstanceState.Starting>();
        runtime.Let("create");
        (await Settled(id)).Should().BeOfType<OperatorAnswer.Accepted>();
        var observed = await supervisor.Ensure(Set(1, (id, 1))).WaitAsync(Guard);

        var running = StateOf(observed, id).Should().BeOfType<InstanceState.Running>().Subject;
        running.LoadedBuild.Should().Be(Build(1));
        running.Contracts.Should().Contain("input");
        running.Health.Status.Should().Be(InstanceHealthStatus.Healthy);
        Encoding.UTF8.GetString(running.Facts.Span).Should().Contain("1.0.0");
        observed.PoolBuild.Should().Be("build-1");
        observed.Instances.Single().Incarnation.Should().BeGreaterThan(0);
        runtime.Steps(id).Should().Equal("create", "start");
    }

    [Fact]
    public async Task The_same_set_starts_nothing_twice()
    {
        var id = Guid.NewGuid();
        await supervisor.Ensure(Set(1, (id, 1)));
        await Settled(id);

        await supervisor.Ensure(Set(1, (id, 1)));
        await supervisor.Ensure(Set(1, (id, 1)));

        runtime.Count("create").Should().Be(1);
    }

    [Fact]
    public async Task A_failing_start_backs_off_by_todays_rules_on_the_clock()
    {
        var id = Guid.NewGuid();
        runtime.Fail("create", new InvalidOperationException("The device is gone."));
        var interval = SupervisorTimings.EnsureInterval;

        await FailedAttemptAsync(1, () => supervisor.Ensure(Set(1, (id, 1))));
        await FailedAttemptAsync(2, () => supervisor.Ensure(Set(1, (id, 1))));
        var early = await supervisor.Ensure(Set(1, (id, 1)));
        clock.Advance(interval - TimeSpan.FromSeconds(1));
        var almost = await supervisor.Ensure(Set(1, (id, 1)));
        runtime.Heal("create");
        clock.Advance(TimeSpan.FromSeconds(1));
        await supervisor.Ensure(Set(1, (id, 1)));
        var third = await Settled(id);

        StateOf(early, id).Should().BeOfType<InstanceState.Failed>();
        StateOf(almost, id).Should().BeOfType<InstanceState.Failed>();
        third.Should().BeOfType<OperatorAnswer.Accepted>();
        runtime.Count("create").Should().Be(3);
    }

    [Fact]
    public async Task A_changed_build_ends_a_back_off_at_once()
    {
        var id = Guid.NewGuid();
        runtime.Fail("create", new InvalidOperationException("The device is gone."));
        await FailedAttemptAsync(1, () => supervisor.Ensure(Set(1, (id, 1))));
        await FailedAttemptAsync(2, () => supervisor.Ensure(Set(1, (id, 1))));
        runtime.Heal("create");

        var observed = await supervisor.Ensure(Set(2, (id, 2)));
        var answer = await Settled(id);

        StateOf(observed, id).Should().BeOfType<InstanceState.Starting>();
        answer.Should().BeOfType<OperatorAnswer.Accepted>();
        runtime.Count("create").Should().Be(3);
    }

    [Fact]
    public async Task A_refused_spec_stands_for_five_minutes_and_is_then_tried_again()
    {
        var id = Guid.NewGuid();
        specs.Refusal = new Fault(InstanceFaults.NotStartable, "The instance is disabled.", new Dictionary<string, string>());
        specs.Hold();
        await supervisor.Ensure(Set(1, (id, 1)));
        await specs.WhenPulled.WaitAsync(Guard);
        specs.Let();
        await cluster.Storage.WhenWritten("supervisor", bytes => Text(bytes).Contains(InstanceFaults.NotStartable, StringComparison.Ordinal)).WaitAsync(Guard);
        var early = await supervisor.Ensure(Set(2, (id, 1)));
        clock.Advance(TimeSpan.FromMinutes(5));
        var retried = await supervisor.Ensure(Set(2, (id, 1)));

        StateOf(retried, id).Should().BeOfType<InstanceState.Starting>();
        StateOf(early, id).Should().BeOfType<InstanceState.Failed>();
        runtime.Count("create").Should().Be(0);
    }

    [Fact]
    public async Task A_reload_carries_the_drain_through_the_activation_without_storing_it()
    {
        var id = Guid.NewGuid();
        runtime.Captured = Drained;
        await supervisor.Ensure(Set(1, (id, 1)));
        await Settled(id);

        await supervisor.Ensure(Set(2, (id, 2)));
        await Settled(id);

        runtime.Steps(id).Should().Equal("create", "start", "capture", "dispose", "create", "start", $"restore:{Convert.ToHexString(Drained)}");
        cluster.Storage.StoredFor("drain").Should().BeNull();
        specs.Pulls.Should().Be(2);
        specs.Releases.Should().Be(1);
    }

    [Fact]
    public async Task A_stopped_instance_keeps_its_drain_for_its_next_start_which_consumes_it()
    {
        var id = Guid.NewGuid();
        runtime.Captured = Drained;
        await supervisor.Ensure(Set(1, (id, 1)));
        await Settled(id);

        await supervisor.Ensure(Set(2));
        await Op(id, new InstanceOperation.Stop());
        var kept = cluster.Storage.StoredFor("drain");
        await supervisor.Ensure(Set(3, (id, 1)));
        await Settled(id);

        Holds(kept!, Encoding.UTF8.GetBytes(Convert.ToBase64String(Drained))).Should().BeTrue();
        runtime.Steps(id).Should().Equal("create", "start", "capture", "dispose", "create", "start", $"restore:{Convert.ToHexString(Drained)}");
        cluster.Storage.StoredFor("drain").Should().BeNull();
    }

    [Fact]
    public async Task No_stored_state_holds_a_configuration_value()
    {
        var id = Guid.NewGuid();
        runtime.Captured = Drained;
        var secret = Encoding.UTF8.GetBytes(ScriptedInstanceSpecs.Secret);
        await supervisor.Ensure(Set(1, (id, 1)));
        await Settled(id);
        await supervisor.Ensure(Set(2, (id, 2)));
        await Settled(id);
        runtime.Fail("create", new InvalidOperationException("The device is gone."));
        await supervisor.Ensure(Set(3, (id, 3)));
        (await Settled(id)).Should().BeOfType<OperatorAnswer.Refused>();

        var stored = cluster.Storage.Stored;

        specs.Pulls.Should().BeGreaterThan(1);
        stored.Should().NotBeEmpty();
        Holds(cluster.Storage.StoredFor("supervisor")!, Encoding.UTF8.GetBytes("fixture.plugin")).Should().BeTrue();
        stored.Should().NotContain(bytes => Holds(bytes, secret));
    }

    [Fact]
    public async Task A_restarted_supervisor_resumes_from_its_persisted_state_and_a_running_instance_is_not_started_twice()
    {
        var id = Guid.NewGuid();
        await supervisor.Ensure(Set(4, (id, 1)));
        await Settled(id);

        await client.GetGrain<IManagementGrain>(0).ForceActivationCollection(TimeSpan.Zero).WaitAsync(Guard);
        var resumed = await supervisor.Observe().WaitAsync(Guard);
        var answer = await Settled(id);

        resumed.Instances.Select(instance => instance.InstanceId).Should().Equal(id);
        answer.Should().BeOfType<OperatorAnswer.Accepted>();
        runtime.Steps(id).Should().Equal("create", "start");
    }

    [Fact]
    public async Task A_restarted_supervisor_keeps_a_persisted_back_off()
    {
        var id = Guid.NewGuid();
        runtime.Fail("create", new InvalidOperationException("The device is gone."));
        await FailedAttemptAsync(1, () => supervisor.Ensure(Set(1, (id, 1))));
        await FailedAttemptAsync(2, () => supervisor.Ensure(Set(1, (id, 1))));
        
        await client.GetGrain<IManagementGrain>(0).ForceActivationCollection(TimeSpan.Zero).WaitAsync(Guard);
        var resumed = await supervisor.Observe().WaitAsync(Guard);
        var early = await supervisor.Ensure(Set(1, (id, 1)));
        runtime.Heal("create");
        clock.Advance(SupervisorTimings.EnsureInterval);
        await supervisor.Ensure(Set(1, (id, 1)));
        var answer = await Settled(id);

        StateOf(resumed, id).Should().BeOfType<InstanceState.Failed>();
        StateOf(early, id).Should().BeOfType<InstanceState.Failed>();
        answer.Should().BeOfType<OperatorAnswer.Accepted>();
        runtime.Count("create").Should().Be(3);
    }

    [Fact]
    public async Task Operator_operations_answer_todays_refusals_and_a_reload_restarts_the_instance()
    {
        var id = Guid.NewGuid();
        var stranger = Guid.NewGuid();
        await supervisor.Ensure(Set(1, (id, 1)));
        await Settled(id);

        var reload = await Op(id, new InstanceOperation.Reload());
        var stopStranger = await Op(stranger, new InstanceOperation.Stop());
        var startStranger = await Op(stranger, new InstanceOperation.Start());
        var reloadStranger = await Op(stranger, new InstanceOperation.Reload());
        var stop = await Op(id, new InstanceOperation.Stop());
        var reloadStopped = await Op(id, new InstanceOperation.Reload());

        reload.Should().BeOfType<OperatorAnswer.Accepted>();
        stopStranger.Should().BeOfType<OperatorAnswer.Accepted>();
        startStranger.Should().BeOfType<OperatorAnswer.Refused>().Which.Code.Should().Be(OperatorCodes.NotEnabled);
        reloadStranger.Should().BeOfType<OperatorAnswer.Refused>().Which.Message.Should().Contain("Enable it before attempting reload");
        stop.Should().BeOfType<OperatorAnswer.Accepted>();
        reloadStopped.Should().BeOfType<OperatorAnswer.Refused>().Which.Message.Should().Contain("Enable it before attempting reload");
        runtime.Count("create").Should().Be(2);
    }

    [Fact]
    public async Task A_hung_start_is_given_up_on_the_clock_and_a_dismissal_stops_the_instance_so_nothing_runs_without_an_entry()
    {
        var id = Guid.NewGuid();
        runtime.Hold("create");
        await supervisor.Ensure(Set(1, (id, 1)));
        await runtime.Reached("create", 1).WaitAsync(Guard);

        clock.Advance(SupervisorTimings.StepBudget);
        await cluster.Storage.WhenWritten("supervisor", bytes => Text(bytes).Contains("\"Phase\":3", StringComparison.Ordinal)).WaitAsync(Guard);
        var failed = await supervisor.Ensure(Set(1, (id, 1)));
        await supervisor.Ensure(Set(2));
        var stopped = await Op(id, new InstanceOperation.Stop());
        runtime.Let("create");

        StateOf(failed, id).Should().BeOfType<InstanceState.Stopping>();
        stopped.Should().BeOfType<OperatorAnswer.Accepted>();
        (await supervisor.Ensure(Set(2))).Instances.Should().BeEmpty();
        runtime.Steps(id).Should().Equal("create", "dispose");
    }

    [Fact]
    public async Task A_sweep_restores_an_instance_whose_activation_was_lost()
    {
        var id = Guid.NewGuid();
        await supervisor.Ensure(Set(1, (id, 1)));
        await Settled(id);
        await client.GetGrain<IPluginInstanceGrain>(id).Stop().WaitAsync(Guard);

        await supervisor.Ensure(Set(1, (id, 1)));
        await runtime.Reached("create", 2).WaitAsync(Guard);
        var answer = await Settled(id);

        answer.Should().BeOfType<OperatorAnswer.Accepted>();
        runtime.Count("create").Should().Be(2);
        StateOf(await supervisor.Observe(), id).Should().BeOfType<InstanceState.Running>();
    }

    [Fact]
    public async Task An_operator_stop_does_not_hold_the_instance_against_the_next_set_that_lists_it()
    {
        var id = Guid.NewGuid();
        await supervisor.Ensure(Set(6, (id, 1)));
        await Settled(id);

        var stop = await Op(id, new InstanceOperation.Stop());
        var stopped = await supervisor.Observe().WaitAsync(Guard);
        var listed = await supervisor.Ensure(Set(6, (id, 1)));
        var running = await Settled(id);

        stop.Should().BeOfType<OperatorAnswer.Accepted>();
        stopped.Instances.Should().BeEmpty();
        StateOf(listed, id).Should().BeOfType<InstanceState.Starting>();
        running.Should().BeOfType<OperatorAnswer.Accepted>();
        runtime.Count("create").Should().Be(2);
    }

    [Fact]
    public async Task An_unready_instance_runs_on_untouched_while_a_neighbour_that_is_no_longer_listed_is_stopped()
    {
        var unready = Guid.NewGuid();
        var dropped = Guid.NewGuid();
        await supervisor.Ensure(Set(1, (unready, 1), (dropped, 1)));
        await Settled(unready);
        await Settled(dropped);

        await supervisor.Ensure(Set(2) with { Unready = [unready] });
        (await Op(dropped, new InstanceOperation.Stop())).Should().BeOfType<OperatorAnswer.Accepted>();
        await Settled(unready);
        var observed = await supervisor.Observe().WaitAsync(Guard);

        observed.Instances.Should().ContainSingle().Which.InstanceId.Should().Be(unready);
        StateOf(observed, unready).Should().BeOfType<InstanceState.Running>();
        runtime.Steps(unready).Should().Equal("create", "start");
    }

    [Fact]
    public async Task Every_answer_repeats_the_number_of_the_last_set_the_backend_sent()
    {
        var first = await supervisor.Ensure(Set(5)).WaitAsync(Guard);
        var observed = await supervisor.Observe().WaitAsync(Guard);
        var lower = await supervisor.Ensure(Set(4)).WaitAsync(Guard);

        first.Generation.Should().Be(5);
        observed.Generation.Should().Be(5);
        lower.Generation.Should().Be(4);
    }

    [Fact]
    public async Task A_healthy_instance_keeps_its_incarnation_through_sweeps_and_a_reload_gives_it_a_new_one()
    {
        var id = Guid.NewGuid();
        await supervisor.Ensure(Set(1, (id, 1)));
        await Settled(id);
        var first = IncarnationOf(await supervisor.Observe(), id);
        runtime.HealthMessage = "refreshed";

        await supervisor.Ensure(Set(1, (id, 1)));
        await Settled(id);
        await supervisor.Ensure(Set(1, (id, 1)));
        await runtime.ReachedHealth(2).WaitAsync(Guard);
        await Settled(id);
        var swept = await supervisor.Observe();
        await supervisor.Ensure(Set(2, (id, 2)));
        await runtime.Reached("create", 2).WaitAsync(Guard);
        await Settled(id);
        var reloaded = IncarnationOf(await supervisor.Observe(), id);

        first.Should().BeGreaterThan(0);
        IncarnationOf(swept, id).Should().Be(first);
        StateOf(swept, id).Should().BeOfType<InstanceState.Running>().Which.Health.Message.Should().Be("refreshed");
        reloaded.Should().NotBe(first);
        runtime.Count("create").Should().Be(2);
    }

    private static long IncarnationOf(PoolObserved observed, Guid id) => observed.Instances.Single(instance => instance.InstanceId == id).Incarnation;

    [Fact]
    public async Task A_replica_s_proxy_reads_the_health_the_instance_has_now_while_the_supervisor_still_holds_the_health_of_its_start()
    {
        var id = Guid.NewGuid();
        await supervisor.Ensure(Set(1, (id, 1))).WaitAsync(Guard);
        (await Settled(id)).Should().BeOfType<OperatorAnswer.Accepted>();
        var proxies = ProxiesOverTheCluster();
        proxies.Apply(EnvelopeCluster.PoolId, await supervisor.Observe().WaitAsync(Guard));
        runtime.HealthMessage = "ready";

        var first = proxies.HealthOf(id);
        await ((GrainPooledInstance)proxies.Find(id)!.Plugin).HealthSettled.WaitAsync(Guard);
        var second = proxies.HealthOf(id);
        var held = StateOf(await supervisor.Observe().WaitAsync(Guard), id);

        first!.Message.Should().BeNull();
        second.Should().Match<PluginHealthReport>(report => report.Status == PluginHealthStatus.Healthy && report.Message == "ready");
        held.Should().BeOfType<InstanceState.Running>().Which.Health.Message.Should().BeNull();
    }

    [Fact]
    public async Task The_backend_enables_configures_reloads_and_disables_an_instance_of_the_pool()
    {
        var id = Guid.NewGuid();
        var rows = new StoredRows(id);
        var config = new FixedPluginConfig();
        config.Hold((id, "fixture.plugin"));
        config.Assign(("fixture.plugin", EnvelopeCluster.PoolId));
        var proxies = ProxiesOverTheCluster();
        var supervisors = new ClusterPoolSupervisors();
        var connected = new ConnectedPool(EnvelopeCluster.PoolId, client);
        var roster = Substitute.For<IPoolClientRoster>();
        roster.Connected().Returns([connected]);
        var applies = Substitute.For<IPoolApplies>();
        applies.ApplyAsync(EnvelopeCluster.PoolId, Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            var desired = await PoolDesiredSets.BuildAsync(EnvelopeCluster.PoolId, rows.Inputs, rows.Builds, CancellationToken.None);
            var observed = await supervisors.EnsureAsync(connected, desired.Set, CancellationToken.None);
            proxies.Apply(EnvelopeCluster.PoolId, observed);
            return (PoolApplied)new PoolApplied.Observed(observed, desired.Refused, desired.Unready, []);
        });
        var silos = Substitute.For<IPoolSiloLiveness>();
        silos.AnySiloAliveAsync(EnvelopeCluster.PoolId, Arg.Any<CancellationToken>()).Returns(true);
        var operations = new PoolOperations(
            config, () => roster, () => supervisors, applies, proxies, () => Substitute.For<IPoolObservationSink>(), silos,
            Microsoft.Extensions.Options.Options.Create(new Reeve.Cluster.ClusterOptions()), TimeProvider.System);

        await applies.ApplyAsync(EnvelopeCluster.PoolId, CancellationToken.None).WaitAsync(Guard);
        var enabled = await operations.OperateAsync(id, PoolOperationKind.Start, CancellationToken.None).WaitAsync(Guard);
        var firstIncarnation = ((GrainPooledInstance)proxies.Find(id)!.Plugin).Incarnation;
        rows.ConfigRevision = 2;
        await applies.ApplyAsync(EnvelopeCluster.PoolId, CancellationToken.None).WaitAsync(Guard);
        await operations.OperateAsync(id, PoolOperationKind.Start, CancellationToken.None).WaitAsync(Guard);
        var configuredIncarnation = ((GrainPooledInstance)proxies.Find(id)!.Plugin).Incarnation;
        var reloaded = await operations.OperateAsync(id, PoolOperationKind.Reload, CancellationToken.None).WaitAsync(Guard);
        var reloadedIncarnation = ((GrainPooledInstance)proxies.Find(id)!.Plugin).Incarnation;
        rows.Enabled = false;
        var disabled = await operations.OperateAsync(id, PoolOperationKind.Stop, CancellationToken.None).WaitAsync(Guard);

        enabled.Should().BeOfType<PoolOperation.Accepted>();
        reloaded.Should().BeOfType<PoolOperation.Accepted>();
        disabled.Should().BeOfType<PoolOperation.Accepted>();
        new[] { firstIncarnation, configuredIncarnation, reloadedIncarnation }.Should().OnlyHaveUniqueItems();
        runtime.Count("create").Should().Be(3);
        (await supervisor.Observe().WaitAsync(Guard)).Instances.Where(instance => instance.State is not InstanceState.Stopped).Should().BeEmpty();
        proxies.Find(id).Should().BeNull();
    }

    private sealed class StoredRows
    {
        private readonly Guid id;

        public StoredRows(Guid id)
        {
            this.id = id;
            Builds.LoadOf(Arg.Any<string>(), Arg.Any<string?>()).Returns(new PooledTypeLoad.Loaded("1.0.0"));
            Builds.BuildAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(new PooledTypeBuild("sha", "digest", "Plugin.dll"));
        }

        public bool Enabled { get; set; } = true;

        public long ConfigRevision { get; set; } = 1;

        public IPooledTypeBuilds Builds { get; } = Substitute.For<IPooledTypeBuilds>();

        public DesiredInputs Inputs => new(
            PluginInstanceState.Build([(id, "fixture.plugin", Enabled, ConfigRevision)], null),
            new PluginPoolAssignmentState(new Dictionary<string, string> { ["fixture.plugin"] = EnvelopeCluster.PoolId }.ToFrozenDictionary()),
            FixedPluginConfig.Empty.Types,
            FixedPluginConfig.Empty.Grants);
    }

    private PooledProxies ProxiesOverTheCluster()
    {
        var bindings = new PooledBindings();
        var factory = PooledFactories.FactoriesOver(bindings, TimeProvider.System)
            .Create("fixture.plugin", "1.0.0", "/plugins/Plugin.dll", PooledFactories.MinimalDeclaration);
        var registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase) { ["fixture.plugin"] = factory },
            new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([]),
            versions: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { ["fixture.plugin"] = "1.0.0" });
        var clients = Substitute.For<IPoolClients>();
        clients.For(EnvelopeCluster.PoolId).Returns(new PoolClientResult.Connected(client));
        var callers = new GrainPoolCallers(clients, bindings, TimeProvider.System);
        return new PooledProxies(registry, () => callers, new FixedPluginConfig(), TimeProvider.System);
    }
}
