using AwesomeAssertions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Cluster;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Cluster.Generations;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster;

public sealed class PluginInstanceConvergenceTests : IDisposable
{
    private const string Type = "acme.driver";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(15);

    private readonly FakeGenerationStore _store = new();
    private readonly FakeRunning _running = new();
    private readonly FakeStarter _starter = new();
    private readonly TimerLog _time = new();
    private readonly RecordingLogger<PluginInstanceConvergence> _logger = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly PluginRegistry _registry = new(
        new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase), new DiscoveryMatcherIndex([]));
    private PluginRuntimeRecords _records;
    private PluginInstanceConvergence? _sut;

    public PluginInstanceConvergenceTests()
    {
        _records = Records(safeMode: false);
        _records.MarkBootFinished();
    }

    public void Dispose() => _stopping.Dispose();

    private PluginInstanceConvergence Convergence(bool safeMode = false)
    {
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(_stopping.Token);
        return new PluginInstanceConvergence(
            _store, new PluginInstanceRowReconciler(_running, NullLogger<PluginInstanceRowReconciler>.Instance), _starter, _records,
            new SafeModeState(safeMode, safeMode ? "test" : null), Options.Create(new PluginsOptions()), _time,
            _logger, lifetime);
    }

    private PluginRuntimeRecords Records(bool safeMode)
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("replica-a");
        var membership = new Reeve.Infrastructure.Cluster.ReplicaProcessIdentity(Substitute.For<Reeve.Infrastructure.Cluster.IReplicaIdentity>());
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(_stopping.Token);
        return new PluginRuntimeRecords(
            _registry, new NativeBootLedger(), new SafeModeState(safeMode, safeMode ? "test" : null), identity, membership,
            Substitute.For<ISystemClock>(), lifetime);
    }

    private static PluginInstanceState Rows(PluginInstanceState? previous, params (Guid Id, bool Enabled, long Revision)[] rows) =>
        PluginInstanceState.Build(rows.Select(row => (row.Id, Type, row.Enabled, row.Revision)), previous);

    private FakeGeneration Publish(PluginInstanceState state) => _store.Publish(("plugin_instance", state));

    private Task Run(
        FakeGeneration generation, long readSeq = 10, bool membershipChanged = false, CancellationToken? superseded = null) =>
        (_sut ??= Convergence()).RunAsync(generation, readSeq, membershipChanged, superseded ?? CancellationToken.None);

    [Fact]
    public async Task A_disabled_row_stops_the_running_instance_with_the_read_stamp()
    {
        var id = Guid.NewGuid();
        _running.Running(id, revision: 1);
        var generation = Publish(Rows(null, (id, false, 1)));

        await Run(generation, readSeq: 42).WaitAsync(Bound);

        _running.Stops.Should().Equal((id, 42L));
        _running.Forgotten.Should().BeEmpty("the row is still there, so only the copy goes");
    }

    [Fact]
    public async Task A_row_that_is_gone_stops_and_forgets_the_instance()
    {
        var id = Guid.NewGuid();
        _running.Running(id, revision: 1);
        var generation = Publish(Rows(null));

        await Run(generation, readSeq: 7).WaitAsync(Bound);

        _running.Stops.Should().Equal((id, 7L));
        _running.Forgotten.Should().Equal(id);
    }

    [Fact]
    public async Task An_edited_row_restarts_a_copy_left_on_an_older_revision()
    {
        var id = Guid.NewGuid();
        _running.Running(id, revision: 1);
        var generation = Publish(Rows(null, (id, true, 2)));

        await Run(generation, readSeq: 9).WaitAsync(Bound);

        _running.Restarts.Should().Equal((id, 2L, 9L));
    }

    [Fact]
    public async Task A_row_the_copy_already_matches_asks_for_nothing()
    {
        var id = Guid.NewGuid();
        _running.Running(id, revision: 2, restartRefusedWhenCurrent: true);
        var generation = Publish(Rows(null, (id, true, 2)));

        await Run(generation).WaitAsync(Bound);

        _running.Stops.Should().BeEmpty();
        _starter.Started.Should().BeEmpty();
    }

    [Fact]
    public async Task An_enabled_row_with_no_copy_here_is_started()
    {
        var id = Guid.NewGuid();
        _starter.Needs.Add(id);
        var generation = Publish(Rows(null, (id, true, 0)));

        await Run(generation).WaitAsync(Bound);

        _starter.Started.Should().Equal(id);
    }

    [Fact]
    public async Task A_start_that_waits_for_a_pool_that_connects_from_outside_logs_no_Warning()
    {
        var id = Guid.NewGuid();
        _starter.Needs.Add(id);
        _starter.Answer = new CallResult.Failed("waits for the pool garage", null) { AwayPoolId = "garage" };
        var generation = Publish(Rows(null, (id, true, 0)));

        await Run(generation).WaitAsync(Bound);

        _starter.Started.Should().Equal(id);
        _logger.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task A_start_that_failed_for_another_reason_logs_the_Warning()
    {
        var id = Guid.NewGuid();
        _starter.Needs.Add(id);
        _starter.Answer = new CallResult.Failed("the plugin threw", null);
        var generation = Publish(Rows(null, (id, true, 0)));

        await Run(generation).WaitAsync(Bound);

        _logger.Entries.Should().ContainSingle(entry =>
            entry.Level == LogLevel.Warning && entry.Message.Contains("did not start on its committed row", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_disabled_row_is_never_offered_to_the_starter()
    {
        var id = Guid.NewGuid();
        _starter.Needs.Add(id);
        var generation = Publish(Rows(null, (id, false, 0)));

        await Run(generation).WaitAsync(Bound);

        _starter.Started.Should().BeEmpty();
    }

    [Fact]
    public async Task A_row_that_changed_in_Current_gets_no_request_while_the_rows_that_did_not_change_proceed()
    {
        var moved = Guid.NewGuid();
        var kept = Guid.NewGuid();
        _running.Running(moved, revision: 1);
        _running.Running(kept, revision: 1);
        var first = Publish(Rows(null, (moved, false, 1), (kept, false, 1)));
        Publish(Rows(first.Get<PluginInstanceState>("plugin_instance"), (moved, true, 1), (kept, false, 1)));

        await Run(first).WaitAsync(Bound);

        _running.Stops.Select(stop => stop.Id).Should().BeEquivalentTo(
            new[] { kept }, "the newer generation holds a different row for the first instance, and acts on it");
    }

    [Fact]
    public async Task A_start_for_a_row_that_changed_in_Current_is_not_requested()
    {
        var moved = Guid.NewGuid();
        var kept = Guid.NewGuid();
        _starter.Needs.AddRange([moved, kept]);
        var first = Publish(Rows(null, (moved, true, 0), (kept, true, 0)));
        Publish(Rows(first.Get<PluginInstanceState>("plugin_instance"), (moved, true, 1), (kept, true, 0)));

        await Run(first).WaitAsync(Bound);

        _starter.Started.Should().Equal(kept);
    }

    [Fact]
    public async Task Safe_mode_applies_nothing()
    {
        var id = Guid.NewGuid();
        _running.Running(id, revision: 1);
        var generation = Publish(Rows(null, (id, false, 1)));

        await Convergence(safeMode: true).RunAsync(generation, 1, false, CancellationToken.None).WaitAsync(Bound);

        _running.Stops.Should().BeEmpty();
    }

    [Fact]
    public async Task Nothing_is_applied_before_boot_has_finished()
    {
        _records = Records(safeMode: false);
        var id = Guid.NewGuid();
        _running.Running(id, revision: 1);
        var generation = Publish(Rows(null, (id, false, 1)));

        var run = Run(generation);
        _running.Stops.Should().BeEmpty();
        run.IsCompleted.Should().BeFalse();

        _records.MarkBootFinished();
        await run.WaitAsync(Bound);

        _running.Stops.Should().ContainSingle();
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task A_change_of_membership_tells_the_targetable_cache(bool membershipChanged, int signals)
    {
        var seen = 0;
        _records.TargetableMayHaveChanged += () => seen++;
        var generation = Publish(Rows(null));

        await Run(generation, membershipChanged: membershipChanged).WaitAsync(Bound);

        seen.Should().Be(signals);
    }

    [Fact]
    public async Task A_start_request_that_could_not_be_issued_is_walked_again_after_the_retry_delay()
    {
        var id = Guid.NewGuid();
        _starter.Needs.Add(id);
        _starter.ThrowOnce = true;
        var generation = Publish(Rows(null, (id, true, 0)));

        var run = Run(generation);
        await _time.TimerWithDue(RetryDelay).WaitAsync(Bound);
        run.IsCompleted.Should().BeFalse("the walk waits out the delay before it tries again");
        _time.Advance(RetryDelay);
        await run.WaitAsync(Bound);

        _starter.Started.Should().Equal(id);
    }

    [Fact]
    public async Task A_stop_request_that_could_not_be_issued_is_walked_again()
    {
        var id = Guid.NewGuid();
        _running.Running(id, revision: 1);
        _running.ThrowOnceOnStop = true;
        var generation = Publish(Rows(null, (id, false, 1)));

        var run = Run(generation);
        await _time.TimerWithDue(RetryDelay).WaitAsync(Bound);
        _time.Advance(RetryDelay);
        await run.WaitAsync(Bound);

        _running.Stops.Should().ContainSingle().Which.Id.Should().Be(id);
    }

    [Fact]
    public async Task A_request_the_lane_refused_is_not_walked_again()
    {
        var id = Guid.NewGuid();
        _starter.Needs.Add(id);
        _starter.Refuse = true;
        var generation = Publish(Rows(null, (id, true, 0)));

        await Run(generation).WaitAsync(Bound);

        _starter.Attempts.Should().Be(1, "a refusal is the lane's to retry and the recovery start's after it");
    }

    [Fact]
    public async Task A_generation_that_is_superseded_while_it_waits_to_retry_asks_for_nothing_more()
    {
        var id = Guid.NewGuid();
        _starter.Needs.Add(id);
        _starter.ThrowOnce = true;
        var generation = Publish(Rows(null, (id, true, 0)));
        using var superseded = new CancellationTokenSource();

        var run = Run(generation, superseded: superseded.Token);
        await _time.TimerWithDue(RetryDelay).WaitAsync(Bound);
        await superseded.CancelAsync();
        await run.WaitAsync(Bound);

        _starter.Attempts.Should().Be(1, "a newer generation walks every row again");
    }

    private sealed class FakeRunning : IRunningPluginInstances
    {
        private readonly List<RunningInstanceRevision> _running = [];
        private readonly HashSet<Guid> _restartRefused = [];

        public List<(Guid Id, long ReadSeq)> Stops { get; } = [];
        public List<(Guid Id, long Revision, long ReadSeq)> Restarts { get; } = [];
        public List<Guid> Forgotten { get; } = [];
        public bool ThrowOnceOnStop { get; set; }

        public void Running(Guid id, long revision, bool restartRefusedWhenCurrent = false)
        {
            _running.Add(new RunningInstanceRevision(id, 1, revision));
            if (restartRefusedWhenCurrent)
                _restartRefused.Add(id);
        }

        public long NextReadSequence() => 1;

        public IReadOnlyList<RunningInstanceRevision> RunningRevisions() => _running.ToArray();

        public IReadOnlyCollection<Guid> FaultedNotRunning() => [];
        public IReadOnlyCollection<Guid> PendingStarts() => [];

        public bool TryRequestStopIfStale(Guid instanceId, long readSeq, out Task<PluginInstanceManager.LaneAnswer> completion)
        {
            if (ThrowOnceOnStop)
            {
                ThrowOnceOnStop = false;
                throw new InvalidOperationException("lane unavailable");
            }

            Stops.Add((instanceId, readSeq));
            completion = Answered();
            return true;
        }

        public bool TryRequestRestartIfBehind(
            Guid instanceId, long storedRevision, long readSeq, out Task<PluginInstanceManager.LaneAnswer> completion)
        {
            var running = _running.First(r => r.InstanceId == instanceId);
            completion = Answered();
            if (running.ConfigRevision >= storedRevision)
                return false;
            Restarts.Add((instanceId, storedRevision, readSeq));
            return true;
        }

        public void RequestForget(Guid instanceId) => Forgotten.Add(instanceId);

        private static Task<PluginInstanceManager.LaneAnswer> Answered() =>
            Task.FromResult(new PluginInstanceManager.LaneAnswer(new CallResult.NotApplicable(), PluginInstanceManager.AnswerThrow.None, null));
    }

    private sealed class FakeStarter : IPluginInstanceStarter
    {
        public List<Guid> Needs { get; } = [];
        public List<Guid> Started { get; } = [];
        public bool ThrowOnce { get; set; }
        public bool Refuse { get; set; }
        public int Attempts { get; private set; }
        public CallResult Answer { get; set; } = new CallResult.Ok("1.0.0");

        public IReadOnlyList<Guid> SelectInstancesNeedingRecovery(IEnumerable<(Guid Id, string PluginTypeId)> enabledInstances) =>
            enabledInstances.Select(instance => instance.Id).Where(Needs.Contains).ToList();

        public bool TryRequestStart(Guid instanceId, out Task<PluginInstanceManager.LaneAnswer> completion)
        {
            Attempts++;
            completion = Task.FromResult(new PluginInstanceManager.LaneAnswer(Answer, PluginInstanceManager.AnswerThrow.None, null));
            if (ThrowOnce)
            {
                ThrowOnce = false;
                throw new InvalidOperationException("lane unavailable");
            }

            if (Refuse)
                return false;
            Started.Add(instanceId);
            return true;
        }
    }
}
