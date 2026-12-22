using System.Collections.Frozen;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Orleans;
using Reeve.Cluster;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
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
    private readonly IClusterGenerations generations = Substitute.For<IClusterGenerations>();
    private readonly List<string> connected = [PoolId];
    private readonly PooledProxies proxies = new(new PluginRegistry(new Dictionary<string, IPluginFactory>(), new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([])), () => throw new InvalidOperationException(), Substitute.For<IClusterGenerations>(), TimeProvider.System);
    private readonly IPoolObservationSink sink = Substitute.For<IPoolObservationSink>();
    private readonly PoolEnsureSignal signal = new();
    private readonly IPoolSiloLiveness silos = Substitute.For<IPoolSiloLiveness>();
    private static readonly TimeSpan ActionBudget = TimeSpan.FromSeconds(55);

    public PoolOperationsTests()
    {
        Head(10);
        silos.AnySiloAliveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);
    }

    private TimeSpan Deadline => Operations().Deadline;

    private PoolOperations Operations()
    {
        var roster = Substitute.For<IPoolClientRoster>();
        roster.Connected().Returns(_ => connected.Select(id => new ConnectedPool(id, Substitute.For<IClusterClient>())).ToList());
        return new PoolOperations(generations, () => roster, () => supervisors, proxies, () => sink, signal, silos, Options.Create(new ClusterOptions { ActionTimeBudget = ActionBudget }), clock);
    }

    private void Head(long head, bool assigned = true, bool enabled = false)
    {
        var generation = Substitute.For<IGeneration>();
        generation.Head.Returns(head);
        generation.Get<PluginInstanceState>(PluginInstanceConvergence.AggregateType).Returns(new PluginInstanceState(new Dictionary<Guid, PluginInstanceRowState> { [instance] = new(Type, enabled, 1) }.ToFrozenDictionary()));
        generation.Get<PluginPoolAssignmentState>(PluginPoolAssignmentState.AggregateType).Returns(new PluginPoolAssignmentState((assigned ? new Dictionary<string, string> { [Type] = PoolId } : []).ToFrozenDictionary()));
        generation.Get<PluginTypeState>(PluginTypeCatchUp.AggregateType).Returns(new PluginTypeState(FrozenDictionary<string, PluginTypeEntry>.Empty));
        generation.Get<PluginGrantState>(PluginGrantConvergence.AggregateType).Returns(new PluginGrantState(FrozenDictionary<string, PluginGrantTypeState>.Empty));
        generations.Current.Returns(generation);
    }

    [Fact]
    public async Task An_accepted_operation_carries_the_head_the_replica_read()
    {
        var answer = await Operations().OperateAsync(instance, PoolOperationKind.Reload, CancellationToken.None);

        answer.Should().BeOfType<PoolOperation.Accepted>();
        supervisors.Operated.Should().Equal((instance, nameof(InstanceOperation.Reload), 10L));
    }

    [Fact]
    public async Task A_refusal_is_answered_with_its_code_and_text_of_the_supervisor()
    {
        supervisors.Answer = _ => new OperatorAnswer.Refused("instance_not_running", "Plugin instance is not running. Check its health for the reason.");

        var answer = await Operations().OperateAsync(instance, PoolOperationKind.Reload, CancellationToken.None);

        answer.Should().Be(new PoolOperation.Refused("instance_not_running", "Plugin instance is not running. Check its health for the reason."));
    }

    [Fact]
    public async Task A_reload_the_supervisor_could_not_finish_because_it_was_deactivated_is_unconfirmed_and_not_a_refusal()
    {
        supervisors.Answer = _ => new OperatorAnswer.Refused(OperatorCodes.Unconfirmed, "The pool supervisor was deactivated before the operation finished.");

        var answer = await Operations().OperateAsync(instance, PoolOperationKind.Reload, CancellationToken.None);

        answer.Should().Be(new PoolOperation.Unconfirmed("The pool supervisor was deactivated before the operation finished."));
    }

    [Fact]
    public async Task A_stale_start_is_sent_again_once_with_the_head_this_replica_reads_now_never_with_the_held_generation()
    {
        supervisors.Answer = generation => generation < 20 ? new OperatorAnswer.Stale(50) : new OperatorAnswer.Accepted();
        supervisors.WhenOperated = () => Head(21);

        var answer = await Operations().OperateAsync(instance, PoolOperationKind.Start, CancellationToken.None);

        answer.Should().BeOfType<PoolOperation.Accepted>();
        supervisors.Operated.Select(operation => operation.Generation).Should().Equal(10L, 21L);
    }

    [Fact]
    public async Task A_stale_stop_goes_straight_to_the_observation_and_is_never_refused()
    {
        supervisors.Answer = _ => new OperatorAnswer.Stale(50);
        supervisors.Observed = new PoolObserved(50, "b", [new ObservedInstance(instance, 0, new InstanceState.Stopped())], ObservationStamps.Fixed);

        var answer = await Operations().OperateAsync(instance, PoolOperationKind.Stop, CancellationToken.None);

        answer.Should().BeOfType<PoolOperation.Accepted>();
        supervisors.Operated.Should().ContainSingle();
    }

    [Fact]
    public async Task A_stop_waits_until_this_replica_reads_the_row_disabled_and_is_sent_at_that_head()
    {
        Head(10, enabled: true);
        supervisors.Observed = new PoolObserved(11, "b", [], ObservationStamps.Fixed);
        var operation = Operations().OperateAsync(instance, PoolOperationKind.Stop, CancellationToken.None);
        supervisors.Operated.Should().BeEmpty();

        Head(11, enabled: false);
        await CommitInstanceChangeAsync();
        var answer = await operation.WaitAsync(Guard);

        answer.Should().BeOfType<PoolOperation.Accepted>();
        supervisors.Operated.Should().Equal((instance, nameof(InstanceOperation.Stop), 11L));
    }

    [Fact]
    public async Task A_committed_assignment_change_wakes_a_waiting_stop_as_well()
    {
        Head(10, enabled: true);
        supervisors.Observed = new PoolObserved(11, "b", [], ObservationStamps.Fixed);
        var operation = Operations().OperateAsync(instance, PoolOperationKind.Stop, CancellationToken.None);

        Head(11, enabled: false);
        var assignments = new PluginPoolAssignmentStateReconciler(null!, Committed()).ResultOf(new PluginPoolAssignmentState(new Dictionary<string, string> { [Type] = PoolId }.ToFrozenDictionary()));
        await assignments.Deferred!(generations.Current!, CancellationToken.None);
        var answer = await operation.WaitAsync(Guard);

        answer.Should().BeOfType<PoolOperation.Accepted>();
    }

    private Task CommitInstanceChangeAsync()
    {
        var state = new PluginInstanceState(new Dictionary<Guid, PluginInstanceRowState> { [instance] = new(Type, false, 1) }.ToFrozenDictionary());
        return new PluginInstanceStateReconciler(null!, Committed()).ResultOf(state, 1, false).Deferred!(generations.Current!, CancellationToken.None);
    }

    private IServiceProvider Committed()
    {
        var registry = new PluginRegistry(new Dictionary<string, IPluginFactory>(), new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([]));
        var pooled = new PooledInstances(generations, registry, proxies, signal, new PoolBackoffResets(), Substitute.For<IPoolOperations>(), () => Reeve.Tests.Shared.NoPoolClients.Instance, clock);
        return new ServiceCollection()
            .AddSingleton<IPooledInstances>(pooled)
            .AddSingleton(Substitute.For<IPluginInstanceConvergence>())
            .AddSingleton(Substitute.For<IPluginPoolAssignmentConvergence>())
            .BuildServiceProvider();
    }

    [Fact]
    public async Task A_stop_whose_row_change_never_reaches_this_replica_is_unconfirmed_at_the_deadline_and_sends_nothing()
    {
        Head(10, enabled: true);
        var operation = Operations().OperateAsync(instance, PoolOperationKind.Stop, CancellationToken.None);

        clock.Advance(Deadline);
        var answer = await operation.WaitAsync(Guard);

        answer.Should().BeOfType<PoolOperation.Unconfirmed>();
        supervisors.Operated.Should().BeEmpty();
    }

    [Fact]
    public async Task A_stop_the_supervisor_refuses_because_the_instance_is_unknown_is_unconfirmed_and_not_a_refusal()
    {
        supervisors.Answer = _ => new OperatorAnswer.Refused("instance_lifecycle_timeout", "A step did not finish.");

        var answer = await Operations().OperateAsync(instance, PoolOperationKind.Stop, CancellationToken.None);

        answer.Should().BeOfType<PoolOperation.Unconfirmed>();
    }

    [Fact]
    public async Task An_instance_the_pool_lists_with_an_unknown_outcome_is_not_taken_for_stopped()
    {
        supervisors.Observed = new PoolObserved(10, "b", [new ObservedInstance(instance, 0, new InstanceState.Failed(new Fault(InstanceFaults.LifecycleTimeout, "unknown", new Dictionary<string, string>())))], ObservationStamps.Fixed);

        var answer = await Operations().OperateAsync(instance, PoolOperationKind.Stop, CancellationToken.None);

        answer.Should().BeOfType<PoolOperation.Unconfirmed>();
    }

    [Fact]
    public async Task An_observation_older_than_the_head_of_the_stop_does_not_confirm_it_when_no_ensure_at_the_head_follows_within_the_ensure_deadline()
    {
        supervisors.Observed = new PoolObserved(9, "b", [new ObservedInstance(instance, 0, new InstanceState.Stopped())], ObservationStamps.Fixed);

        var operation = Operations().OperateAsync(instance, PoolOperationKind.Stop, CancellationToken.None);
        await signal.WaitAsync(CancellationToken.None).WaitAsync(Guard);
        clock.Advance(PoolInstanceReconciler.EnsureDeadline);
        var answer = await operation.WaitAsync(Guard);

        answer.Should().BeOfType<PoolOperation.Unconfirmed>();
    }

    [Fact]
    public async Task A_stop_of_an_instance_its_supervisor_never_held_asks_for_an_ensure_and_is_confirmed_once_the_pool_is_observed_at_the_head()
    {
        supervisors.Observed = new PoolObserved(9, "b", [], ObservationStamps.Fixed);

        var operation = Operations().OperateAsync(instance, PoolOperationKind.Stop, CancellationToken.None);
        await signal.WaitAsync(CancellationToken.None).WaitAsync(Guard);
        operation.IsCompleted.Should().BeFalse();
        supervisors.Observed = new PoolObserved(10, "b", [], ObservationStamps.Fixed);
        proxies.Apply(PoolId, supervisors.Observed);
        var answer = await operation.WaitAsync(Guard);

        answer.Should().BeOfType<PoolOperation.Accepted>();
    }

    [Fact]
    public async Task An_instance_the_row_of_which_is_gone_is_stopped_in_the_pool_a_proxy_knows_it_in()
    {
        proxies.Apply(PoolId, new PoolObserved(1, "b", [new ObservedInstance(instance, 0, new InstanceState.Starting())], ObservationStamps.Fixed));
        var generation = Substitute.For<IGeneration>();
        generation.Head.Returns(12);
        generation.Get<PluginInstanceState>(PluginInstanceConvergence.AggregateType).Returns(new PluginInstanceState(FrozenDictionary<Guid, PluginInstanceRowState>.Empty));
        generation.Get<PluginPoolAssignmentState>(PluginPoolAssignmentState.AggregateType).Returns(new PluginPoolAssignmentState(FrozenDictionary<string, string>.Empty));
        generation.Get<PluginTypeState>(PluginTypeCatchUp.AggregateType).Returns(new PluginTypeState(FrozenDictionary<string, PluginTypeEntry>.Empty));
        generation.Get<PluginGrantState>(PluginGrantConvergence.AggregateType).Returns(new PluginGrantState(FrozenDictionary<string, PluginGrantTypeState>.Empty));
        generations.Current.Returns(generation);
        supervisors.Observed = new PoolObserved(12, "b", [new ObservedInstance(instance, 0, new InstanceState.Stopped())], ObservationStamps.Fixed);

        var answer = await Operations().OperateAsync(instance, PoolOperationKind.Stop, CancellationToken.None);

        answer.Should().BeOfType<PoolOperation.Accepted>();
        supervisors.Operated.Should().Equal((instance, nameof(InstanceOperation.Stop), 12L));
    }

    [Fact]
    public async Task A_stale_answer_to_the_retry_is_refused_with_a_text_that_asks_to_try_again()
    {
        supervisors.Answer = _ => new OperatorAnswer.Stale(50);

        var answer = await Operations().OperateAsync(instance, PoolOperationKind.Start, CancellationToken.None);

        answer.Should().BeOfType<PoolOperation.Refused>().Which.Code.Should().Be(PoolOperations.Stale);
        supervisors.Operated.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_reload_is_never_stale()
    {
        supervisors.Answer = _ => new OperatorAnswer.Accepted();

        await Operations().OperateAsync(instance, PoolOperationKind.Reload, CancellationToken.None);

        supervisors.Operated.Should().ContainSingle();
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

    [Fact]
    public async Task A_stop_the_supervisor_accepted_while_the_pool_still_lists_the_instance_running_is_unconfirmed()
    {
        supervisors.Observed = new PoolObserved(10, "b", [new ObservedInstance(instance, 3, new InstanceState.Starting())], ObservationStamps.Fixed);

        var answer = await Operations().OperateAsync(instance, PoolOperationKind.Stop, CancellationToken.None);

        answer.Should().BeOfType<PoolOperation.Unconfirmed>();
    }

    [Fact]
    public async Task A_confirmed_stop_applies_the_fresh_observation_to_the_proxies_and_the_records()
    {
        supervisors.Observed = new PoolObserved(10, "b", [new ObservedInstance(instance, 0, new InstanceState.Stopped())], ObservationStamps.Fixed);

        await Operations().OperateAsync(instance, PoolOperationKind.Stop, CancellationToken.None);

        sink.Received(1).Apply(PoolId, supervisors.Observed);
    }

    [Theory]
    [InlineData(PoolOperationKind.Reload)]
    [InlineData(PoolOperationKind.Start)]
    public async Task An_accepted_reload_or_start_applies_the_observation_that_follows_it_so_this_replica_no_longer_reads_the_instance_starting(PoolOperationKind kind)
    {
        proxies.Apply(PoolId, new PoolObserved(10, "b", [new ObservedInstance(instance, 0, new InstanceState.Starting())], ObservationStamps.Fixed));
        supervisors.Observed = new PoolObserved(10, "b", [new ObservedInstance(instance, 0, new InstanceState.Failed(new Fault("instance_start_failed", "after", new Dictionary<string, string>())))], ObservationStamps.Fixed);

        var answer = await Operations().OperateAsync(instance, kind, CancellationToken.None);

        answer.Should().BeOfType<PoolOperation.Accepted>();
        sink.Received(1).Apply(PoolId, supervisors.Observed);
        proxies.Settling(ConnectedPools.Of(PoolId)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_refused_reload_applies_no_observation()
    {
        supervisors.Answer = _ => new OperatorAnswer.Refused("instance_not_running", "not running");

        await Operations().OperateAsync(instance, PoolOperationKind.Reload, CancellationToken.None);

        sink.DidNotReceiveWithAnyArgs().Apply(default!, default!);
    }

    [Theory]
    [InlineData(PoolOperationKind.Reload)]
    [InlineData(PoolOperationKind.Start)]
    public async Task A_reload_or_start_on_a_replica_that_has_read_no_generation_is_unreachable_and_throws_nothing(PoolOperationKind kind)
    {
        proxies.Apply(PoolId, new PoolObserved(1, "b", [new ObservedInstance(instance, 0, new InstanceState.Starting())], ObservationStamps.Fixed));
        generations.Current.Returns((IGeneration?)null);

        var answer = await Operations().OperateAsync(instance, kind, CancellationToken.None);

        answer.Should().BeOfType<PoolOperation.Unreachable>();
        supervisors.Operated.Should().BeEmpty();
    }

    [Fact]
    public async Task An_instance_that_runs_in_no_pool_is_not_placed_and_a_pool_this_replica_has_no_client_for_is_unreachable()
    {
        Head(10, assigned: false);
        var notPlaced = await Operations().OperateAsync(instance, PoolOperationKind.Stop, CancellationToken.None);
        Head(10);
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

    private sealed class Scripted : IPoolSupervisors
    {
        public List<(Guid Instance, string Operation, long Generation)> Operated { get; } = [];

        public Func<long, OperatorAnswer> Answer { get; set; } = _ => new OperatorAnswer.Accepted();

        public PoolObserved Observed { get; set; } = new(10, "b", [], ObservationStamps.Fixed);

        public Action? WhenOperated { get; set; }

        public bool Hang { get; set; }

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<PoolObserved> EnsureAsync(ConnectedPool pool, DesiredInstances desired, CancellationToken cancellationToken) => Task.FromResult(Observed);

        public Task<SpreadAnswer> SpreadAsync(ConnectedPool pool, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<PoolObserved> ObserveAsync(ConnectedPool pool, CancellationToken cancellationToken) => Task.FromResult(Observed);

        public async Task<OperatorAnswer> OperateAsync(ConnectedPool pool, Guid instanceId, InstanceOperation operation, long generation, CancellationToken cancellationToken)
        {
            Operated.Add((instanceId, operation.GetType().Name, generation));
            Started.TrySetResult();
            WhenOperated?.Invoke();
            if (Hang)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            return Answer(generation);
        }
    }
}
