using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Orleans;
using Reeve.Cluster;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Supervision;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Supervision;

public sealed class PoolOperationsTests
{
    private const string PoolId = "pool-a";
    private const string Type = "fixture.plugin";
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    private readonly Guid instance = Guid.NewGuid();
    private readonly FakeTimeProvider clock = new();
    private readonly Scripted supervisors = new();
    private readonly FixedPluginConfig config = new();
    private readonly List<string> connected = [PoolId];
    private readonly PooledProxies proxies = new(new PluginRegistry(new Dictionary<string, IPluginFactory>(), new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([])), () => throw new InvalidOperationException(), new FixedPluginConfig(), TimeProvider.System);
    private readonly IPoolObservationSink sink = Substitute.For<IPoolObservationSink>();
    private readonly IPoolApplies applies = Substitute.For<IPoolApplies>();
    private readonly IPoolSiloLiveness silos = Substitute.For<IPoolSiloLiveness>();
    private static readonly TimeSpan ActionBudget = TimeSpan.FromSeconds(55);

    public PoolOperationsTests()
    {
        config.Hold((instance, Type));
        config.Assign((Type, PoolId));
        silos.AnySiloAliveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);
        AppliedShows();
    }

    private TimeSpan Deadline => Operations().Deadline;

    private PoolOperations Operations()
    {
        var roster = Substitute.For<IPoolClientRoster>();
        roster.Connected().Returns(_ => connected.Select(id => new ConnectedPool(id, Substitute.For<IClusterClient>())).ToList());
        return new PoolOperations(config, () => roster, () => supervisors, applies, proxies, () => sink, silos, Options.Create(new ClusterOptions { ActionTimeBudget = ActionBudget }), clock);
    }

    private static PoolObserved Shows(params ObservedInstance[] instances) => new("b", instances, ObservationStamps.Fixed);

    private void AppliedShows(params ObservedInstance[] instances) =>
        applies.ApplyAsync(PoolId, Arg.Any<CancellationToken>()).Returns(new PoolApplied.Observed(Shows(instances), [], [], []));

    private ObservedInstance In(InstanceState state) => new(instance, 0, state);

    private static InstanceState Failed(string code, string message) => new InstanceState.Failed(new Fault(code, message, new Dictionary<string, string>()));

    private async Task<PoolOperation> AfterTheNextReadAsync(Task<PoolOperation> operation)
    {
        var read = supervisors.NextRead();
        while (!read.IsCompleted)
        {
            clock.Advance(PoolInstanceReconciler.SettleInterval);
            await Task.Yield();
        }

        return await operation.WaitAsync(Guard);
    }

    [Theory]
    [InlineData(PoolOperationKind.Start)]
    [InlineData(PoolOperationKind.Reload)]
    public async Task A_start_or_reload_goes_straight_to_the_supervisor_without_applying_the_set(PoolOperationKind kind)
    {
        var answer = await Operations().OperateAsync(instance, kind, CancellationToken.None);

        answer.Should().BeOfType<PoolOperation.Accepted>();
        supervisors.Operated.Should().Equal((instance, kind.ToString()));
        await applies.DidNotReceiveWithAnyArgs().ApplyAsync(default!, default);
    }

    [Fact]
    public async Task A_stop_applies_the_set_and_is_accepted_when_the_pool_no_longer_lists_the_instance()
    {
        var answer = await Operations().OperateAsync(instance, PoolOperationKind.Stop, CancellationToken.None);

        answer.Should().BeOfType<PoolOperation.Accepted>();
        await applies.Received(1).ApplyAsync(PoolId, Arg.Any<CancellationToken>());
        supervisors.Operated.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_stop_that_takes_time_reads_the_pool_every_second_until_the_instance_is_stopped_or_gone(bool gone)
    {
        AppliedShows(In(new InstanceState.Stopping()));
        supervisors.Observed = gone ? Shows() : Shows(In(new InstanceState.Stopped()));

        var answer = await AfterTheNextReadAsync(Operations().OperateAsync(instance, PoolOperationKind.Stop, CancellationToken.None));

        answer.Should().BeOfType<PoolOperation.Accepted>();
        sink.Received(1).Apply(PoolId, supervisors.Observed);
    }

    [Theory]
    [InlineData(InstanceFaults.StopFailed)]
    [InlineData(InstanceFaults.LifecycleTimeout)]
    [InlineData(InstanceFaults.LifecycleUnconfirmed)]
    public async Task A_stop_that_failed_or_has_an_unknown_outcome_is_unconfirmed_and_says_why(string code)
    {
        AppliedShows(In(new InstanceState.Stopping()));
        supervisors.Observed = Shows(In(Failed(code, "The device did not let go.")));

        var answer = await AfterTheNextReadAsync(Operations().OperateAsync(instance, PoolOperationKind.Stop, CancellationToken.None));

        answer.Should().BeOfType<PoolOperation.Unconfirmed>().Which.Reason.Should().Contain("The device did not let go.");
    }

    [Fact]
    public async Task A_stop_whose_instance_never_ends_is_unconfirmed_at_the_deadline()
    {
        AppliedShows(In(new InstanceState.Stopping()));
        supervisors.Observed = Shows(In(new InstanceState.Stopping()));
        var operation = Operations().OperateAsync(instance, PoolOperationKind.Stop, CancellationToken.None);

        clock.Advance(Deadline);

        (await operation.WaitAsync(Guard)).Should().BeOfType<PoolOperation.Unconfirmed>();
    }

    [Fact]
    public async Task A_stop_whose_set_could_not_be_applied_is_unconfirmed_and_one_no_connected_replica_took_is_unreachable()
    {
        applies.ApplyAsync(PoolId, Arg.Any<CancellationToken>()).Returns<PoolApplied>(_ => throw new InvalidOperationException("The database is away."));
        var failed = await Operations().OperateAsync(instance, PoolOperationKind.Stop, CancellationToken.None);
        applies.ApplyAsync(PoolId, Arg.Any<CancellationToken>()).Returns(new PoolApplied.NotConnected());
        var notConnected = await Operations().OperateAsync(instance, PoolOperationKind.Stop, CancellationToken.None);

        failed.Should().BeOfType<PoolOperation.Unconfirmed>();
        notConnected.Should().BeOfType<PoolOperation.Unreachable>();
    }

    [Fact]
    public async Task An_instance_the_row_of_which_is_gone_is_stopped_in_the_pool_a_proxy_knows_it_in()
    {
        proxies.Apply(PoolId, Shows(In(new InstanceState.Starting())));
        config.Hold();

        var answer = await Operations().OperateAsync(instance, PoolOperationKind.Stop, CancellationToken.None);

        answer.Should().BeOfType<PoolOperation.Accepted>();
        await applies.Received(1).ApplyAsync(PoolId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_refusal_is_answered_with_its_code_and_text_of_the_supervisor()
    {
        supervisors.Answer = new OperatorAnswer.Refused("instance_not_running", "Plugin instance is not running. Check its health for the reason.");

        var answer = await Operations().OperateAsync(instance, PoolOperationKind.Reload, CancellationToken.None);

        answer.Should().Be(new PoolOperation.Refused("instance_not_running", "Plugin instance is not running. Check its health for the reason."));
    }

    [Fact]
    public async Task A_reload_the_supervisor_could_not_finish_because_it_was_deactivated_is_unconfirmed_and_not_a_refusal()
    {
        supervisors.Answer = new OperatorAnswer.Refused(OperatorCodes.Unconfirmed, "The pool supervisor was deactivated before the operation finished.");

        var answer = await Operations().OperateAsync(instance, PoolOperationKind.Reload, CancellationToken.None);

        answer.Should().Be(new PoolOperation.Unconfirmed("The pool supervisor was deactivated before the operation finished."));
    }

    [Fact]
    public async Task A_pool_that_does_not_answer_within_the_deadline_is_unconfirmed_while_the_supervisor_carries_on()
    {
        supervisors.Hang = true;
        var operation = Operations().OperateAsync(instance, PoolOperationKind.Reload, CancellationToken.None);
        await supervisors.Started.Task.WaitAsync(Guard);

        clock.Advance(Deadline);
        var answer = await operation.WaitAsync(Guard);

        answer.Should().BeOfType<PoolOperation.Unconfirmed>();
    }

    [Fact]
    public void The_deadline_is_the_action_time_budget_less_the_margin_of_the_lease_holder_call()
    {
        Operations().Deadline.Should().Be(ActionBudget - TimeSpan.FromSeconds(2));
    }

    [Theory]
    [InlineData(PoolOperationKind.Reload)]
    [InlineData(PoolOperationKind.Start)]
    public async Task An_accepted_reload_or_start_applies_the_observation_that_follows_it_so_this_replica_no_longer_reads_the_instance_starting(PoolOperationKind kind)
    {
        proxies.Apply(PoolId, Shows(new ObservedInstance(instance, 0, new InstanceState.Starting())));
        supervisors.Observed = Shows(new ObservedInstance(instance, 0, new InstanceState.Failed(new Fault("instance_start_failed", "after", new Dictionary<string, string>()))));

        var answer = await Operations().OperateAsync(instance, kind, CancellationToken.None);

        answer.Should().BeOfType<PoolOperation.Accepted>();
        sink.Received(1).Apply(PoolId, supervisors.Observed);
        proxies.Settling(ConnectedPools.Of(PoolId)).Should().BeEmpty();
    }

    [Fact]
    public async Task An_instance_that_runs_in_no_pool_is_not_placed_and_a_pool_this_replica_has_no_client_for_is_unreachable()
    {
        config.Assign();
        var notPlaced = await Operations().OperateAsync(instance, PoolOperationKind.Stop, CancellationToken.None);
        config.Assign((Type, PoolId));
        connected.Clear();
        var unreachable = await Operations().OperateAsync(instance, PoolOperationKind.Stop, CancellationToken.None);

        notPlaced.Should().BeOfType<PoolOperation.NotPlaced>();
        unreachable.Should().BeOfType<PoolOperation.Unreachable>();
        supervisors.Operated.Should().BeEmpty();
    }

    [Fact]
    public async Task A_stop_for_a_pool_with_no_live_silo_needs_no_connected_pool_and_a_start_or_reload_still_does()
    {
        connected.Clear();
        silos.AnySiloAliveAsync(PoolId, Arg.Any<CancellationToken>()).Returns(false);

        var stop = await Operations().OperateAsync(instance, PoolOperationKind.Stop, CancellationToken.None);
        var start = await Operations().OperateAsync(instance, PoolOperationKind.Start, CancellationToken.None);
        var reload = await Operations().OperateAsync(instance, PoolOperationKind.Reload, CancellationToken.None);

        stop.Should().BeOfType<PoolOperation.Accepted>();
        start.Should().BeOfType<PoolOperation.Unreachable>();
        reload.Should().BeOfType<PoolOperation.Unreachable>();
        supervisors.Operated.Should().BeEmpty();
    }

    [Fact]
    public async Task A_reload_that_failed_applies_the_observation_that_follows_it_so_this_replica_reads_the_failure()
    {
        supervisors.Answer = new OperatorAnswer.Refused(InstanceFaults.StartFailed, "The start failed.");
        supervisors.Observed = Shows(In(Failed(InstanceFaults.StartFailed, "The start failed.")));

        await Operations().OperateAsync(instance, PoolOperationKind.Reload, CancellationToken.None);

        sink.Received(1).Apply(PoolId, supervisors.Observed);
        proxies.StateOf(instance).Should().BeOfType<InstanceState.Failed>();
    }

    [Fact]
    public async Task A_start_applies_the_set_first_and_waits_for_the_instance_to_fail_or_run()
    {
        AppliedShows(In(new InstanceState.Starting()));
        var fault = new Fault(InstanceFaults.StartFailed, "The start failed.", new Dictionary<string, string>());

        var started = Pooled(applyToProxies: true).WhenStartedAsync(instance, Deadline, CancellationToken.None);
        started.IsCompleted.Should().BeFalse();
        await applies.Received(1).ApplyAsync(PoolId, Arg.Any<CancellationToken>());
        proxies.Apply(PoolId, Shows(In(new InstanceState.Failed(fault))));

        (await started.WaitAsync(Guard)).Should().Be(new PooledStart.Failed(fault));
        supervisors.Operated.Should().BeEmpty();
    }

    [Fact]
    public async Task A_start_of_an_instance_that_stands_failed_after_the_set_is_applied_asks_the_supervisor_to_start_it_now()
    {
        proxies.Apply(PoolId, Shows(In(Failed(InstanceFaults.StartFailed, "yesterday"))));
        supervisors.Answer = new OperatorAnswer.Refused(InstanceFaults.StartFailed, "today");
        supervisors.Observed = Shows(In(Failed(InstanceFaults.StartFailed, "today")));

        var started = await Pooled().WhenStartedAsync(instance, Deadline, CancellationToken.None);

        supervisors.Operated.Should().Equal((instance, nameof(PoolOperationKind.Start)));
        started.Should().BeOfType<PooledStart.Failed>().Which.Fault.Message.Should().Be("today");
    }

    [Fact]
    public async Task A_start_of_an_instance_whose_type_is_refused_fails_at_once_with_the_text_of_the_refusal()
    {
        applies.ApplyAsync(PoolId, Arg.Any<CancellationToken>()).Returns(new PoolApplied.Observed(Shows(), [new RefusedInstance(instance, Type, "The manifest is missing.")], [], []));

        var started = await Pooled().WhenStartedAsync(instance, Deadline, CancellationToken.None);

        started.Should().BeOfType<PooledStart.Failed>().Which.Fault.Message.Should().Be("The manifest is missing.");
    }

    [Fact]
    public async Task A_start_whose_set_could_not_be_applied_keeps_waiting_and_is_unconfirmed_at_its_deadline()
    {
        applies.ApplyAsync(PoolId, Arg.Any<CancellationToken>()).Returns<PoolApplied>(_ => throw new InvalidOperationException("The database is away."));

        var started = Pooled().WhenStartedAsync(instance, Deadline, CancellationToken.None);
        started.IsCompleted.Should().BeFalse();
        clock.Advance(Deadline);

        (await started.WaitAsync(Guard)).Should().BeOfType<PooledStart.Unconfirmed>();
    }

    private PooledInstances Pooled(bool applyToProxies = false)
    {
        if (applyToProxies)
        {
            applies.When(asked => asked.ApplyAsync(PoolId, Arg.Any<CancellationToken>())).Do(_ => proxies.Apply(PoolId, Shows(In(new InstanceState.Starting()))));
        }

        var registry = new PluginRegistry(new Dictionary<string, IPluginFactory>(), new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([]));
        return new PooledInstances(config, registry, proxies, new PoolEnsureSignal(), applies, Operations(), () => Reeve.Tests.Shared.NoPoolClients.Instance, clock, NullLogger<PooledInstances>.Instance);
    }

    private sealed class Scripted : IPoolSupervisors
    {
        private readonly TaskCompletionSource read = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<(Guid Instance, string Operation)> Operated { get; } = [];

        public OperatorAnswer Answer { get; set; } = new OperatorAnswer.Accepted();

        public PoolObserved Observed { get; set; } = Shows();

        public bool Hang { get; set; }

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task NextRead() => read.Task;

        public Task<PoolObserved> EnsureAsync(ConnectedPool pool, DesiredInstances desired, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Only the grain of the pool sends a set.");

        public Task<SpreadAnswer> SpreadAsync(ConnectedPool pool, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<PoolObserved> ObserveAsync(ConnectedPool pool, CancellationToken cancellationToken)
        {
            read.TrySetResult();
            return Task.FromResult(Observed);
        }

        public async Task<OperatorAnswer> OperateAsync(ConnectedPool pool, Guid instanceId, InstanceOperation operation, CancellationToken cancellationToken)
        {
            Operated.Add((instanceId, operation.GetType().Name));
            Started.TrySetResult();
            if (Hang)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            return Answer;
        }
    }
}
