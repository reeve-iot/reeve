using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Orleans;
using Orleans.Runtime;
using Reeve.PluginHost.Grains;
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
        cluster = await EnvelopeCluster.StartAsync(_ => { }, _ => { }, lifecycle: new PoolLifecycle(runtime, specs, "build-1"), runtimeClock: clock);
        client = await cluster.ClientAsync();
        supervisor = client.GetGrain<IPoolSupervisorGrain>(EnvelopeCluster.PoolId);
    }

    public async ValueTask DisposeAsync() => await cluster.DisposeAsync();

    private static InstanceBuild Build(long version) => new("fixture.plugin", "sha", null, version);

    private static DesiredInstances Set(long generation, params (Guid Id, long Version)[] instances) =>
        new(generation, [.. instances.Select(instance => new DesiredInstance(instance.Id, Build(instance.Version)))]);

    private Task<OperatorAnswer> Settled(Guid id) => supervisor.Operate(id, new InstanceOperation.Start()).WaitAsync(Guard);

    private async Task<OperatorAnswer> FailedAttemptAsync(Guid id, int attempt, Func<Task> trigger)
    {
        runtime.Hold("create");
        await trigger();
        await runtime.Reached("create", attempt).WaitAsync(Guard);
        var settled = Settled(id);
        await Barrier();
        runtime.Let("create");
        return await settled;
    }

    private Task Barrier() => supervisor.Ensure(new DesiredInstances(0, [])).WaitAsync(Guard);

    private static InstanceState StateOf(PoolObserved observed, Guid id) => observed.Instances.Single(instance => instance.InstanceId == id).State;

    private static bool Holds(byte[] bytes, byte[] needle) => bytes.AsSpan().IndexOf(needle) >= 0;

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
    public async Task An_older_desired_set_sent_after_a_newer_one_starts_and_stops_nothing()
    {
        var kept = Guid.NewGuid();
        var lagging = Guid.NewGuid();
        await supervisor.Ensure(Set(2, (kept, 1)));
        await Settled(kept);

        var answer = await supervisor.Ensure(Set(1, (lagging, 1))).WaitAsync(Guard);

        answer.Generation.Should().Be(2);
        answer.Instances.Select(instance => instance.InstanceId).Should().Equal(kept);
        StateOf(answer, kept).Should().BeOfType<InstanceState.Running>();
        runtime.Steps(lagging).Should().BeEmpty();
        runtime.Steps(kept).Should().Equal("create", "start");
        specs.Pulls.Should().Be(1);
    }

    [Fact]
    public async Task An_older_set_cannot_revive_an_instance_a_newer_set_dropped()
    {
        var id = Guid.NewGuid();
        await supervisor.Ensure(Set(2, (id, 1)));
        await Settled(id);
        await supervisor.Ensure(Set(3));
        (await supervisor.Operate(id, new InstanceOperation.Stop()).WaitAsync(Guard)).Should().BeOfType<OperatorAnswer.Accepted>();

        var answer = await supervisor.Ensure(Set(2, (id, 1))).WaitAsync(Guard);

        answer.Generation.Should().Be(3);
        answer.Instances.Should().BeEmpty();
        runtime.Steps(id).Should().Equal("create", "start", "capture", "dispose");
    }

    [Fact]
    public async Task An_equal_generation_starts_nothing_twice()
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

        var first = await FailedAttemptAsync(id, 1, () => supervisor.Ensure(Set(1, (id, 1))));
        var second = await FailedAttemptAsync(id, 2, () => supervisor.Ensure(Set(1, (id, 1))));
        var early = await supervisor.Ensure(Set(1, (id, 1)));
        clock.Advance(interval - TimeSpan.FromSeconds(1));
        var almost = await supervisor.Ensure(Set(1, (id, 1)));
        runtime.Heal("create");
        clock.Advance(TimeSpan.FromSeconds(1));
        await supervisor.Ensure(Set(1, (id, 1)));
        var third = await Settled(id);

        first.Should().BeOfType<OperatorAnswer.Refused>();
        second.Should().BeOfType<OperatorAnswer.Refused>();
        StateOf(early, id).Should().BeOfType<InstanceState.Failed>();
        StateOf(almost, id).Should().BeOfType<InstanceState.Failed>();
        third.Should().BeOfType<OperatorAnswer.Accepted>();
        runtime.Count("create").Should().Be(3);
    }

    [Fact]
    public async Task A_newer_configuration_ends_a_back_off_at_once()
    {
        var id = Guid.NewGuid();
        runtime.Fail("create", new InvalidOperationException("The device is gone."));
        await FailedAttemptAsync(id, 1, () => supervisor.Ensure(Set(1, (id, 1))));
        await FailedAttemptAsync(id, 2, () => supervisor.Ensure(Set(1, (id, 1))));
        runtime.Heal("create");

        var observed = await supervisor.Ensure(Set(2, (id, 2)));
        var answer = await Settled(id);

        StateOf(observed, id).Should().BeOfType<InstanceState.Starting>();
        answer.Should().BeOfType<OperatorAnswer.Accepted>();
        runtime.Count("create").Should().Be(3);
    }

    [Fact]
    public async Task A_refused_spec_stands_until_the_build_changes()
    {
        var id = Guid.NewGuid();
        specs.Refusal = new Fault(InstanceFaults.NotStartable, "The instance is disabled.", new Dictionary<string, string>());
        specs.Hold();
        await supervisor.Ensure(Set(1, (id, 1)));
        await specs.WhenPulled.WaitAsync(Guard);
        var settled = Settled(id);
        await Barrier();
        specs.Let();

        var refused = await settled;
        clock.Advance(TimeSpan.FromHours(1));
        var later = await supervisor.Ensure(Set(1, (id, 1)));

        refused.Should().BeOfType<OperatorAnswer.Refused>().Which.Code.Should().Be(InstanceFaults.NotStartable);
        StateOf(later, id).Should().BeOfType<InstanceState.Failed>();
        specs.Pulls.Should().Be(1);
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
        await supervisor.Operate(id, new InstanceOperation.Stop()).WaitAsync(Guard);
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
        await supervisor.Operate(id, new InstanceOperation.Stop()).WaitAsync(Guard);
        runtime.Heal("create");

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
        var resumed = await supervisor.Ensure(Set(0)).WaitAsync(Guard);
        var answer = await Settled(id);

        resumed.Generation.Should().Be(4);
        resumed.Instances.Select(instance => instance.InstanceId).Should().Equal(id);
        answer.Should().BeOfType<OperatorAnswer.Accepted>();
        runtime.Steps(id).Should().Equal("create", "start");
    }

    [Fact]
    public async Task A_restarted_supervisor_keeps_a_persisted_back_off()
    {
        var id = Guid.NewGuid();
        runtime.Fail("create", new InvalidOperationException("The device is gone."));
        await FailedAttemptAsync(id, 1, () => supervisor.Ensure(Set(1, (id, 1))));
        await FailedAttemptAsync(id, 2, () => supervisor.Ensure(Set(1, (id, 1))));
        await cluster.Storage.WhenWritten("supervisor", bytes => Encoding.UTF8.GetString(bytes).Contains("\"Attempts\":2", StringComparison.Ordinal)).WaitAsync(Guard);

        await client.GetGrain<IManagementGrain>(0).ForceActivationCollection(TimeSpan.Zero).WaitAsync(Guard);
        var resumed = await supervisor.Ensure(Set(0)).WaitAsync(Guard);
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

        var reload = await supervisor.Operate(id, new InstanceOperation.Reload()).WaitAsync(Guard);
        var stopStranger = await supervisor.Operate(stranger, new InstanceOperation.Stop()).WaitAsync(Guard);
        var startStranger = await supervisor.Operate(stranger, new InstanceOperation.Start()).WaitAsync(Guard);
        var reloadStranger = await supervisor.Operate(stranger, new InstanceOperation.Reload()).WaitAsync(Guard);
        var stop = await supervisor.Operate(id, new InstanceOperation.Stop()).WaitAsync(Guard);
        var reloadStopped = await supervisor.Operate(id, new InstanceOperation.Reload()).WaitAsync(Guard);
        var start = await supervisor.Operate(id, new InstanceOperation.Start()).WaitAsync(Guard);

        reload.Should().BeOfType<OperatorAnswer.Accepted>();
        stopStranger.Should().BeOfType<OperatorAnswer.Accepted>();
        startStranger.Should().BeOfType<OperatorAnswer.Refused>().Which.Code.Should().Be(OperatorCodes.NotEnabled);
        reloadStranger.Should().BeOfType<OperatorAnswer.Refused>().Which.Message.Should().Contain("Enable it before attempting reload");
        stop.Should().BeOfType<OperatorAnswer.Accepted>();
        reloadStopped.Should().BeOfType<OperatorAnswer.Refused>().Which.Message.Should().Contain("Check its health for the reason");
        start.Should().BeOfType<OperatorAnswer.Accepted>();
        runtime.Count("create").Should().Be(3);
    }
}
