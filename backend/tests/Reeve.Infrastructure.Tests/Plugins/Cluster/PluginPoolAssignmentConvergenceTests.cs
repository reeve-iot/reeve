using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Cluster;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster;

public sealed class PluginPoolAssignmentConvergenceTests : IDisposable
{
    private const string TypeT = "acme-type-t";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(15);

    private readonly FakeRunningPools _running = new();
    private readonly FakeMisplacedScopes _scopes = new();
    private readonly TimerLog _time = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly RecordingLog<PluginPoolAssignmentConvergence> _log = new();
    private readonly PluginRegistry _registry = new(
        new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase), new DiscoveryMatcherIndex([]));
    private readonly PluginRuntimeRecords _records;

    public PluginPoolAssignmentConvergenceTests()
    {
        _records = Records();
        _running.Order = _scopes.Order;
    }

    public void Dispose() => _stopping.Dispose();

    private PluginPoolAssignmentConvergence Convergence(bool safeMode = false, IWaitingInstanceStarts? starts = null)
    {
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(_stopping.Token);
        return new PluginPoolAssignmentConvergence(
            _scopes, _running, _records, new SafeModeState(safeMode, safeMode ? "test" : null), Options.Create(new PluginsOptions()), _time,
            _log, lifetime, starts ?? Substitute.For<IWaitingInstanceStarts>());
    }

    private PluginRuntimeRecords Records()
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("replica-a");
        var membership = new Reeve.Infrastructure.Cluster.ReplicaProcessIdentity(Substitute.For<Reeve.Infrastructure.Cluster.IReplicaIdentity>());
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(_stopping.Token);
        return new PluginRuntimeRecords(
            _registry, new NativeBootLedger(), new SafeModeState(false, null), identity, membership,
            Substitute.For<ISystemClock>(), lifetime);
    }

    private static MisplacedInstance Misplaced(Guid instanceId) => new(instanceId, TypeT, "default", "second");

    [Fact]
    public async Task Safe_mode_applies_nothing()
    {
        _records.MarkBootFinished();
        _running.Misplaced.Add(Misplaced(Guid.NewGuid()));

        await Convergence(safeMode: true).RunAsync(CancellationToken.None).WaitAsync(Bound);

        _scopes.Walks.Should().Be(0);
        _running.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_run_waits_for_the_boot_before_it_walks()
    {
        _running.Misplaced.Add(Misplaced(Guid.NewGuid()));

        var run = Convergence().RunAsync(CancellationToken.None);
        run.IsCompleted.Should().BeFalse();
        _scopes.Walks.Should().Be(0);
        _records.MarkBootFinished();
        await run.WaitAsync(Bound);

        _scopes.Walks.Should().Be(1);
        _running.Requests.Should().HaveCount(1);
    }

    [Fact]
    public async Task A_walk_ends_the_misplaced_scopes_before_it_requests_any_reload_and_a_walk_that_moves_every_instance_is_settled_at_once()
    {
        _records.MarkBootFinished();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        _running.Misplaced.AddRange([Misplaced(first), Misplaced(second)]);

        await Convergence().RunAsync(CancellationToken.None).WaitAsync(Bound);

        _running.Order.Should().Equal("scopes", "reload", "reload");
        _running.Requests.Select(request => request.InstanceId).Should().BeEquivalentTo([first, second]);
        _running.Requests.Should().OnlyContain(request => request.AssignedPoolId == "second");
        _log.At(LogLevel.Information).Should().HaveCount(2).And.OnlyContain(line =>
            line.Contains(TypeT, StringComparison.Ordinal) && line.Contains("'default'", StringComparison.Ordinal) && line.Contains("'second'", StringComparison.Ordinal));
        _log.At(LogLevel.Information).Should().Contain(line => line.Contains(first.ToString(), StringComparison.Ordinal));
        _log.At(LogLevel.Information).Should().Contain(line => line.Contains(second.ToString(), StringComparison.Ordinal));
        _log.At(LogLevel.Warning).Should().BeEmpty();
    }

    [Fact]
    public async Task A_walk_that_leaves_an_instance_misplaced_warns_twice_once_for_the_failed_move_and_once_for_the_unsettled_walk_each_naming_type_instance_and_both_pools_and_the_next_walk_after_the_retry_delay_settles()
    {
        _records.MarkBootFinished();
        var instance = Guid.NewGuid();
        _running.Misplaced.Add(Misplaced(instance));
        _running.Refusals = 1;

        var run = Convergence().RunAsync(CancellationToken.None);
        await _time.TimerWithDue(RetryDelay).WaitAsync(Bound);

        run.IsCompleted.Should().BeFalse("the instance is still in another pool than the one its type is assigned to");
        var warnings = _log.At(LogLevel.Warning);
        warnings.Should().HaveCount(2, "one line for the failed move and one for the walk that is not settled");
        warnings.Should().OnlyContain(line =>
            line.Contains(TypeT, StringComparison.Ordinal) && line.Contains(instance.ToString(), StringComparison.Ordinal)
            && line.Contains("'default'", StringComparison.Ordinal) && line.Contains("'second'", StringComparison.Ordinal));
        _log.At(LogLevel.Information).Should().BeEmpty();
        _time.Advance(RetryDelay);
        await run.WaitAsync(Bound);

        _running.Requests.Should().HaveCount(2);
        _log.At(LogLevel.Warning).Should().HaveCount(2, "the second walk moved it and warned of nothing more");
        _log.At(LogLevel.Information).Should().ContainSingle().Which.Should().Contain(instance.ToString());
    }

    [Fact]
    public async Task A_move_whose_start_failed_after_the_old_copy_stopped_warns_once_naming_instance_type_pools_and_result_and_the_walk_is_settled()
    {
        _records.MarkBootFinished();
        var instance = Guid.NewGuid();
        _running.Misplaced.Add(Misplaced(instance));
        _running.FailAndLeave = true;

        await Convergence().RunAsync(CancellationToken.None).WaitAsync(Bound);

        _running.Requests.Should().HaveCount(1, "no second walk is due");
        var warning = _log.At(LogLevel.Warning).Should().ContainSingle().Subject;
        warning.Should().Contain(TypeT).And.Contain(instance.ToString()).And.Contain("'default'").And.Contain("'second'")
            .And.Contain("the start failed");
        _log.At(LogLevel.Information).Should().BeEmpty();
    }

    [Theory]
    [InlineData("not-applicable")]
    [InlineData("gone")]
    [InlineData("not-started")]
    public async Task A_move_that_was_not_applicable_gone_or_not_started_logs_no_warning(string result)
    {
        _records.MarkBootFinished();
        _running.Misplaced.Add(Misplaced(Guid.NewGuid()));
        _running.Answer = result switch
        {
            "not-applicable" => new CallResult.NotApplicable(),
            "gone" => new CallResult.Gone(),
            _ => new CallResult.NotStarted(NotStartedReason.RowDisabled),
        };

        await Convergence().RunAsync(CancellationToken.None).WaitAsync(Bound);

        _running.Requests.Should().HaveCount(1);
        _log.At(LogLevel.Warning).Should().BeEmpty();
        _log.At(LogLevel.Information).Should().BeEmpty();
    }

    [Fact]
    public async Task A_walk_whose_scope_ending_throws_is_unsettled_and_tried_again()
    {
        _records.MarkBootFinished();
        _scopes.ThrowOnce = true;
        _running.Misplaced.Add(Misplaced(Guid.NewGuid()));

        var run = Convergence().RunAsync(CancellationToken.None);
        await _time.TimerWithDue(RetryDelay).WaitAsync(Bound);

        run.IsCompleted.Should().BeFalse();
        _running.Requests.Should().BeEmpty("the walk stopped before it requested anything");
        _log.At(LogLevel.Warning).Should().ContainSingle();
        _time.Advance(RetryDelay);
        await run.WaitAsync(Bound);

        _running.Requests.Should().HaveCount(1);
    }

    [Fact]
    public async Task A_run_whose_generation_was_superseded_ends_without_walking_again()
    {
        _records.MarkBootFinished();
        _running.Misplaced.Add(Misplaced(Guid.NewGuid()));
        _running.Refusals = 100;
        using var superseded = new CancellationTokenSource();

        var run = Convergence().RunAsync(superseded.Token);
        await _time.TimerWithDue(RetryDelay).WaitAsync(Bound);
        await superseded.CancelAsync();
        await run.WaitAsync(Bound);

        _running.Requests.Should().HaveCount(1);
    }

    [Fact]
    public async Task A_newly_placed_type_has_its_waiting_instances_started_without_a_restart()
    {
        _records.MarkBootFinished();
        var starts = Substitute.For<IWaitingInstanceStarts>();
        Func<string, bool>? selected = null;
        starts.RecoverInstancesAsync(Arg.Do<Func<string, bool>>(selector => selected = selector), Arg.Any<CancellationToken>()).Returns(1);

        await Convergence(starts: starts).RunAsync(CancellationToken.None, new HashSet<string> { TypeT }).WaitAsync(Bound);

        await starts.Received(1).RecoverInstancesAsync(Arg.Any<Func<string, bool>>(), Arg.Any<CancellationToken>());
        selected!(TypeT.ToUpperInvariant()).Should().BeTrue();
        selected("acme-other").Should().BeFalse();
    }

    [Fact]
    public async Task A_pass_that_placed_no_type_starts_no_waiting_instance()
    {
        _records.MarkBootFinished();
        var starts = Substitute.For<IWaitingInstanceStarts>();

        await Convergence(starts: starts).RunAsync(CancellationToken.None).WaitAsync(Bound);

        await starts.DidNotReceive().RecoverInstancesAsync(Arg.Any<Func<string, bool>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_reconciler_hands_the_types_placed_since_the_previous_generation_to_the_convergence()
    {
        var convergence = Substitute.For<IPluginPoolAssignmentConvergence>();
        convergence.RunAsync(Arg.Any<CancellationToken>(), Arg.Any<IReadOnlySet<string>?>()).Returns(Task.CompletedTask);
        var services = new ServiceCollection().AddSingleton(convergence).BuildServiceProvider();
        var factory = new ReconcileDbContextFactory(Options.Create(new ClusterOptions()), Substitute.For<IServiceProvider>());
        var reconciler = new PluginPoolAssignmentStateReconciler(factory, services);
        var previous = PluginPoolAssignmentState.Build([new PluginPoolAssignment("acme-old", "main", DateTimeOffset.UnixEpoch)], null);
        var next = PluginPoolAssignmentState.Build(
            [new PluginPoolAssignment("acme-old", "main", DateTimeOffset.UnixEpoch), new PluginPoolAssignment("acme-new", "main", DateTimeOffset.UnixEpoch)],
            previous);

        await reconciler.ResultOf(next, previous).Deferred!(Substitute.For<IGeneration>(), CancellationToken.None);

        await convergence.Received(1).RunAsync(
            Arg.Any<CancellationToken>(), Arg.Is<IReadOnlySet<string>?>(placed => placed!.SetEquals(new[] { "acme-new" })));
    }

    [Fact]
    public void The_first_generation_places_nothing_because_the_boot_recovery_starts_the_instances()
    {
        var first = PluginPoolAssignmentState.Build([new PluginPoolAssignment("acme-old", "main", DateTimeOffset.UnixEpoch)], null);

        first.PlacedSince(null).Should().BeEmpty();
    }

    [Fact]
    public async Task Every_assignment_generation_runs_the_convergence_with_the_token_of_its_supersession()
    {
        var convergence = Substitute.For<IPluginPoolAssignmentConvergence>();
        convergence.RunAsync(Arg.Any<CancellationToken>(), Arg.Any<IReadOnlySet<string>?>()).Returns(Task.CompletedTask);
        var services = new ServiceCollection().AddSingleton(convergence).BuildServiceProvider();
        var factory = new ReconcileDbContextFactory(Options.Create(new ClusterOptions()), Substitute.For<IServiceProvider>());
        var reconciler = new PluginPoolAssignmentStateReconciler(factory, services);
        using var superseded = new CancellationTokenSource();

        await reconciler.ResultOf(PluginPoolAssignmentState.Build([], null)).Deferred!(Substitute.For<IGeneration>(), superseded.Token);

        await convergence.Received(1).RunAsync(superseded.Token, Arg.Any<IReadOnlySet<string>?>());
    }

    [Fact]
    public async Task The_reason_of_a_refused_move_is_kept_until_the_instance_is_moved()
    {
        _records.MarkBootFinished();
        var instance = Guid.NewGuid();
        _running.Misplaced.Add(Misplaced(instance));
        _running.Refusals = 1;
        var convergence = Convergence();

        var run = convergence.RunAsync(CancellationToken.None);
        await _time.TimerWithDue(RetryDelay).WaitAsync(Bound);

        convergence.RefusalOf(instance, "second").Should().Be("the target pool refused the type");
        convergence.RefusalOf(Guid.NewGuid(), "second").Should().BeNull();
        _time.Advance(RetryDelay);
        await run.WaitAsync(Bound);

        convergence.RefusalOf(instance, "second").Should().BeNull();
    }

    [Fact]
    public async Task The_reason_leaves_when_the_assignment_returns_to_the_pool_the_instance_runs_in()
    {
        _records.MarkBootFinished();
        var instance = Guid.NewGuid();
        _running.Misplaced.Add(Misplaced(instance));
        _running.Refusals = 1;
        var convergence = Convergence();
        using var superseded = new CancellationTokenSource();

        var run = convergence.RunAsync(superseded.Token);
        await _time.TimerWithDue(RetryDelay).WaitAsync(Bound);
        convergence.RefusalOf(instance, "second").Should().NotBeNull();
        _running.Misplaced.Clear();
        _time.Advance(RetryDelay);
        await run.WaitAsync(Bound);

        convergence.RefusalOf(instance, "second").Should().BeNull();
    }

    [Fact]
    public async Task A_thrown_move_keeps_a_reason_without_the_exceptions_text()
    {
        _records.MarkBootFinished();
        var instance = Guid.NewGuid();
        _running.Misplaced.Add(Misplaced(instance));
        _running.Held[instance] = new TaskCompletionSource<PluginInstanceManager.LaneAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        _running.Held[instance].SetException(new InvalidOperationException("secret detail"));
        var convergence = Convergence();
        using var superseded = new CancellationTokenSource();

        var run = convergence.RunAsync(superseded.Token);
        await _time.TimerWithDue(RetryDelay).WaitAsync(Bound);
        await superseded.CancelAsync();
        await run.WaitAsync(Bound);

        convergence.RefusalOf(instance, "second").Should().Be("the move failed");
    }

    [Fact]
    public async Task Two_moves_observed_in_one_walk_each_keep_their_reason()
    {
        _records.MarkBootFinished();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        _running.Misplaced.AddRange([Misplaced(first), Misplaced(second)]);
        _running.Held[first] = new TaskCompletionSource<PluginInstanceManager.LaneAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        _running.Held[second] = new TaskCompletionSource<PluginInstanceManager.LaneAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var convergence = Convergence();
        using var superseded = new CancellationTokenSource();

        var run = convergence.RunAsync(superseded.Token);
        await Task.WhenAll(
            Task.Run(() => _running.Held[first].SetResult(Answer(CallResult.Failed.Refusal("the first pool refused", null, false)))),
            Task.Run(() => _running.Held[second].SetResult(Answer(CallResult.Failed.Refusal("the second pool refused", null, false)))))
            .WaitAsync(Bound);
        await _time.TimerWithDue(RetryDelay).WaitAsync(Bound);
        await superseded.CancelAsync();
        await run.WaitAsync(Bound);

        convergence.RefusalOf(first, "second").Should().Be("the first pool refused");
        convergence.RefusalOf(second, "second").Should().Be("the second pool refused");
    }

    [Fact]
    public async Task A_failed_result_that_is_no_refusal_keeps_a_reason_without_its_text()
    {
        _records.MarkBootFinished();
        var instance = Guid.NewGuid();
        _running.Misplaced.Add(Misplaced(instance));
        _running.Held[instance] = new TaskCompletionSource<PluginInstanceManager.LaneAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        _running.Held[instance].SetResult(Answer(new CallResult.Failed("secret detail", null)));
        var convergence = Convergence();
        using var superseded = new CancellationTokenSource();

        var run = convergence.RunAsync(superseded.Token);
        await _time.TimerWithDue(RetryDelay).WaitAsync(Bound);
        await superseded.CancelAsync();
        await run.WaitAsync(Bound);

        convergence.RefusalOf(instance, "second").Should().Be("the move failed");
    }

    [Fact]
    public async Task A_move_refused_for_a_lost_lease_keeps_a_readable_name_of_that_result()
    {
        _records.MarkBootFinished();
        var instance = Guid.NewGuid();
        _running.Misplaced.Add(Misplaced(instance));
        _running.Held[instance] = new TaskCompletionSource<PluginInstanceManager.LaneAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        _running.Held[instance].SetResult(Answer(new CallResult.Refused(RefusalKind.LeaseLost)));
        var convergence = Convergence();
        using var superseded = new CancellationTokenSource();

        var run = convergence.RunAsync(superseded.Token);
        await _time.TimerWithDue(RetryDelay).WaitAsync(Bound);
        await superseded.CancelAsync();
        await run.WaitAsync(Bound);

        convergence.RefusalOf(instance, "second").Should().Be("the move ended with a refusal, the lease was lost");
    }

    [Fact]
    public async Task A_reason_is_answered_only_for_the_pool_the_move_was_refused_for()
    {
        _records.MarkBootFinished();
        var instance = Guid.NewGuid();
        _running.Misplaced.Add(Misplaced(instance));
        _running.Refusals = 1;
        var convergence = Convergence();
        using var superseded = new CancellationTokenSource();

        var run = convergence.RunAsync(superseded.Token);
        await _time.TimerWithDue(RetryDelay).WaitAsync(Bound);
        await superseded.CancelAsync();
        await run.WaitAsync(Bound);

        convergence.RefusalOf(instance, "second").Should().Be("the target pool refused the type");
        convergence.RefusalOf(instance, "third").Should().BeNull();
    }

    [Fact]
    public async Task A_reason_of_a_move_that_left_the_instance_in_no_misplaced_state_is_dropped_when_the_walk_ends()
    {
        _records.MarkBootFinished();
        var instance = Guid.NewGuid();
        _running.Misplaced.Add(Misplaced(instance));
        _running.FailAndLeave = true;
        var convergence = Convergence();

        await convergence.RunAsync(CancellationToken.None).WaitAsync(Bound);

        convergence.RefusalOf(instance, "second").Should().BeNull();
    }

    [Fact]
    public async Task The_pool_placements_answer_the_reason_the_convergence_kept()
    {
        _records.MarkBootFinished();
        var instance = Guid.NewGuid();
        _running.Misplaced.Add(Misplaced(instance));
        _running.Refusals = 1;
        var convergence = Convergence();
        var placements = new PoolPlacements(_running, convergence);
        using var superseded = new CancellationTokenSource();

        var run = convergence.RunAsync(superseded.Token);
        await _time.TimerWithDue(RetryDelay).WaitAsync(Bound);
        await superseded.CancelAsync();
        await run.WaitAsync(Bound);

        placements.MoveRefusalOf(instance, "second").Should().Be("the target pool refused the type");
        placements.MoveRefusalOf(instance, "third").Should().BeNull();
    }

    private static PluginInstanceManager.LaneAnswer Answer(CallResult result) =>
        new(result, PluginInstanceManager.AnswerThrow.None, null);

    private sealed class FakeMisplacedScopes : IMisplacedScopes
    {
        public List<string> Order { get; } = [];

        public int Walks { get; private set; }

        public bool ThrowOnce { get; set; }

        public Task<int> EndMisplacedAsync(CancellationToken cancellationToken)
        {
            Walks++;
            Order.Add("scopes");
            if (ThrowOnce)
            {
                ThrowOnce = false;
                throw new InvalidOperationException("the scopes cannot be ended");
            }

            return Task.FromResult(0);
        }
    }

    private sealed class FakeRunningPools : IRunningPluginPools
    {
        public List<string> Order { get; set; } = [];

        public List<MisplacedInstance> Misplaced { get; } = [];

        public List<MisplacedInstance> Requests { get; } = [];

        public int Refusals { get; set; }

        public bool FailAndLeave { get; set; }

        public CallResult? Answer { get; set; }

        public Dictionary<Guid, TaskCompletionSource<PluginInstanceManager.LaneAnswer>> Held { get; } = [];

        IReadOnlyList<MisplacedInstance> IRunningPluginPools.Misplaced() => [.. Misplaced];

        IReadOnlyDictionary<Guid, string> IRunningPluginPools.RunningPools() => new Dictionary<Guid, string>();

        bool IRunningPluginPools.TryRequestReloadForPool(Guid instanceId, string assignedPoolId, out Task<PluginInstanceManager.LaneAnswer> completion)
        {
            var instance = Misplaced.Single(each => each.InstanceId == instanceId);
            Requests.Add(instance);
            Order.Add("reload");
            if (Held.TryGetValue(instanceId, out var held))
            {
                completion = held.Task;
                return true;
            }

            if (Answer is not null)
            {
                Misplaced.Remove(instance);
                completion = Task.FromResult(new PluginInstanceManager.LaneAnswer(Answer, PluginInstanceManager.AnswerThrow.None, null));
                return true;
            }

            if (FailAndLeave)
            {
                Misplaced.Remove(instance);
                completion = Task.FromResult(new PluginInstanceManager.LaneAnswer(CallResult.Failed.Refusal("the start failed", null, false), PluginInstanceManager.AnswerThrow.None, null));
                return true;
            }

            if (Refusals > 0)
            {
                Refusals--;
                completion = Task.FromResult(new PluginInstanceManager.LaneAnswer(CallResult.Failed.Refusal("the target pool refused the type", null, false), PluginInstanceManager.AnswerThrow.None, null));
                return true;
            }

            Misplaced.Remove(instance);
            completion = Task.FromResult(new PluginInstanceManager.LaneAnswer(new CallResult.Ok("1.0.0"), PluginInstanceManager.AnswerThrow.None, null));
            return true;
        }
    }
}
