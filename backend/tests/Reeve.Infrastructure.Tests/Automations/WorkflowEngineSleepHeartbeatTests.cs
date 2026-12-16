using System.Collections.Concurrent;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Automations;
using Reeve.Application.Workflows;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Xunit;
using ReeveWorkflow.Core.Model;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Blocks;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowEngineSleepHeartbeatTests : IDisposable
{
    private readonly ILoggerFactory _loggerFactory = Substitute.For<ILoggerFactory>();
    private readonly IServiceScopeFactory _scopeFactory = Substitute.For<IServiceScopeFactory>();
    private readonly IWorkflowExecutionNotifier _notifier = Substitute.For<IWorkflowExecutionNotifier>();
    private readonly string _dbName = Guid.NewGuid().ToString();
    private readonly ReeveDbContext _db;

    public WorkflowEngineSleepHeartbeatTests()
    {
        _db = NewDbContext();
        _scopeFactory.CreateScope().Returns(_ =>
        {
            var scope = Substitute.For<IServiceScope>();
            var serviceProvider = Substitute.For<IServiceProvider>();
            WorkflowContextForTests.ServedBy(serviceProvider, NewDbContext());
            scope.ServiceProvider.Returns(serviceProvider);
            return scope;
        });
    }

    private ReeveDbContext NewDbContext() =>
        new(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(_dbName)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options);

    public void Dispose() => _db.Dispose();

    private void SeedUser(Guid userId)
    {
        if (_db.Users.Any(u => u.Id == userId)) return;
        _db.Users.Add(new User(userId, $"user_{userId:N}", "Test User", null, UserStatus.Active, false));
        _db.SaveChanges();
    }

    private async Task<Workflow> SeedSleepWorkflowAsync(Guid userId, int durationMs)
    {
        var definition = JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new { id = "__workflow_input__", blockTypeId = "WorkflowInput" },
                new { id = "sleep", blockTypeId = "WaitForDuration", configuration = new Dictionary<string, object?> { ["DurationMs"] = durationMs } }
            },
            edges = new[]
            {
                new { id = "c0", sourceNodeId = "__workflow_input__", targetNodeId = "sleep", mappings = Array.Empty<object>() }
            }
        });

        var workflow = SeededWorkflow.New(
            Guid.NewGuid(), "SleepHeartbeatTest", null,
            definition, null, null, true, userId, DateTimeOffset.UtcNow);

#pragma warning disable CS0618
        var version = new WorkflowVersion(
            Guid.NewGuid(), workflow.Id, 1, workflow.SeededDefinition(),
            workflow.SeededInputParameters(), workflow.SeededOutputParameters(),
#pragma warning restore CS0618
            userId, DateTimeOffset.UtcNow, isPublished: true, publishedAtUtc: DateTimeOffset.UtcNow);

        _db.WorkflowStore().Workflows.Add(workflow);
        await _db.SaveBothAsync();
        workflow.SetCurrentVersion(version, DateTimeOffset.UtcNow);
        _db.WorkflowStore().WorkflowVersions.Add(version);
        await _db.SaveBothAsync();

        return workflow;
    }

    [Fact]
    public async Task LongSleep_renews_last_transition_so_a_live_sleeper_is_not_stale_reclaimable()
    {
        var userId = Guid.NewGuid();
        SeedUser(userId);

        const int pollSeconds = 1;
        const int durationMs = 3200;

        var workflow = await SeedSleepWorkflowAsync(userId, durationMs);

        var store = new RenewTrackingStateStore();
        var registry = new WorkflowBlockRegistry([new WaitForDurationBlockFactory()], [], true);
        var clock = new TimerCountingClock();
        var engine = TestWorkflowEngine.Create(
            _scopeFactory, registry, _loggerFactory,
            TestDomainMetrics.Create(), _notifier,
            Options.Create(new WorkflowOptions
            {
                Engine = new WorkflowEngineOptions { CancellationPollSeconds = pollSeconds, ReplicaId = "replica-alive" }
            }),
            runState: store,
            timeProvider: clock);

        await clock.DriveAsync(() => engine.ExecuteAsync(workflow.Id, null, null), TimeSpan.FromSeconds(pollSeconds));

        store.Transitions.Should().Contain(t => t.From == WorkflowRunStateStatus.Running
                                             && t.To == WorkflowRunStateStatus.Sleeping,
            "the sleep block must mark the row Sleeping before delaying");
        store.Transitions.Should().Contain(t => t.From == WorkflowRunStateStatus.Sleeping
                                             && t.To == WorkflowRunStateStatus.Running,
            "the sleep block must mark the row Running again after the delay");

        var heartbeats = store.Transitions
            .Where(t => t.From == WorkflowRunStateStatus.Sleeping
                     && t.To == WorkflowRunStateStatus.Sleeping)
            .ToList();
        heartbeats.Should().NotBeEmpty(
            "a live long-sleep must renew last_transition_utc so the 5-min stale-reclaim never fires on it");
        heartbeats.Should().NotBeEmpty().And.OnlyContain(t => t.OwnedByReplicaId == "replica-alive",
            "each heartbeat must re-assert ownership by the live replica");

        var finalRow = await store.GetAsync(store.RowId, CancellationToken.None);
        finalRow.Should().NotBeNull();
        var staleCutoff = DateTimeOffset.UtcNow.AddMinutes(-5);
        finalRow!.LastTransitionUtc.Should().BeAfter(staleCutoff,
            "a renewing live sleeper must never fall behind the resume service's 5-minute stale cutoff");

        var bumps = store.LastTransitionTimeline.OrderBy(t => t).ToList();
        bumps.Count.Should().BeGreaterThanOrEqualTo(3,
            "Begin + Running->Sleeping + at least one heartbeat must each advance last_transition_utc");
        for (var i = 1; i < bumps.Count; i++)
        {
            (bumps[i] - bumps[i - 1]).Should().BeLessThan(TimeSpan.FromMinutes(5),
                "no gap between renewals may reach the stale-reclaim window");
        }
    }

    [Fact]
    public async Task A_peer_reclaim_mid_sleep_stops_the_run_and_never_takes_the_row_back()
    {
        var userId = Guid.NewGuid();
        SeedUser(userId);

        const int pollSeconds = 1;
        const int durationMs = 3200;
        var workflow = await SeedSleepWorkflowAsync(userId, durationMs);

        var store = new PeerStealStateStore(stealOwnerId: "replica-peer");
        var registry = new WorkflowBlockRegistry([new WaitForDurationBlockFactory()], [], true);
        var clock = new TimerCountingClock();
        var engine = TestWorkflowEngine.Create(
            _scopeFactory, registry, _loggerFactory,
            TestDomainMetrics.Create(), _notifier,
            Options.Create(new WorkflowOptions
            {
                Engine = new WorkflowEngineOptions { CancellationPollSeconds = pollSeconds, ReplicaId = "replica-alive" }
            }),
            runState: store,
            timeProvider: clock);

        var run = () => clock.DriveAsync(() => engine.ExecuteAsync(workflow.Id, null, null), TimeSpan.FromSeconds(pollSeconds));

        var lost = (await run.Should().ThrowAsync<WorkflowRunOwnershipLostException>(
            "a replica that no longer holds the row stops instead of walking the rest of the graph beside the peer"))
            .Which;
        lost.Loss.Should().Be(WorkflowRunOwnershipLoss.ReclaimedByPeer, "the row read back names another replica");
        lost.NodeId.Should().Be("sleep", "the loss was found by the sleep the run was in");

        store.CommittedHeartbeatsByReplicaAlive.Should().Be(0,
            "the heartbeat must not flip a peer-reclaimed row back to the original owner");

        store.HeartbeatAttemptsAfterTheSteal.Should().Be(0,
            "a replica that read the row in a peer's name stops rather than renewing itself back into it");

        store.CompleteCalls.Should().Be(0, "a row this replica lost is not a row it may end");
        var row = await store.GetAsync(store.RowId, CancellationToken.None);
        row!.Status.Should().Be(WorkflowRunStateStatus.Sleeping, "the peer's row stays where the peer found it");
        row.OwnedByReplicaId.Should().Be("replica-peer", "ownership stays with whoever reclaimed the row");
    }

    private sealed class TimerCountingClock : FakeTimeProvider
    {
        private readonly object _gate = new();
        private readonly List<(int Count, TaskCompletionSource Reached)> _waiters = [];
        private int _created;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            List<TaskCompletionSource> reached;
            lock (_gate)
            {
                _created++;
                reached = _waiters.Where(w => w.Count <= _created).Select(w => w.Reached).ToList();
                _waiters.RemoveAll(w => w.Count <= _created);
            }
            reached.ForEach(r => r.TrySetResult());
            return timer;
        }

        public async Task DriveAsync(Func<Task> start, TimeSpan step)
        {
            int seen;
            lock (_gate) seen = _created;
            var run = start();
            for (var moves = 0; moves < 100; moves++)
            {
                var next = WhenCreated(++seen);
                if (await Task.WhenAny(next, run).WaitAsync(TimeSpan.FromSeconds(10)) == run)
                    break;
                Advance(step);
            }
            await run.WaitAsync(TimeSpan.FromSeconds(10));
        }

        private Task WhenCreated(int count)
        {
            lock (_gate)
            {
                if (_created >= count)
                    return Task.CompletedTask;
                var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Add((count, reached));
                return reached.Task;
            }
        }
    }

    private sealed record TransitionInfo(
        WorkflowRunStateStatus From,
        WorkflowRunStateStatus To,
        string? OwnedByReplicaId,
        DateTimeOffset At);

    private sealed class RenewTrackingStateStore : IWorkflowRunStateStore
    {
        private readonly object _gate = new();
        private WorkflowRunStateRow? _row;
        private readonly ConcurrentQueue<TransitionInfo> _transitions = new();
        private readonly ConcurrentQueue<DateTimeOffset> _lastTransitionTimeline = new();

        public Guid RowId => _row?.ExecutionId ?? Guid.Empty;
        public IReadOnlyList<TransitionInfo> Transitions => _transitions.ToList();
        public IReadOnlyList<DateTimeOffset> LastTransitionTimeline => _lastTransitionTimeline.ToList();

        public Task<Guid> BeginAsync(WorkflowRunStateBegin request, CancellationToken cancellationToken)
        {
            var id = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            lock (_gate)
            {
                _row = new WorkflowRunStateRow
                {
                    ExecutionId = id,
                    WorkflowId = request.WorkflowId,
                    WorkflowVersion = request.WorkflowVersion,
                    Status = WorkflowRunStateStatus.Running,
                    VariablesJson = request.VariablesJson,
                    OwnedByReplicaId = request.OwnedByReplicaId,
                    LastTransitionUtc = now
                };
                _lastTransitionTimeline.Enqueue(now);
            }
            return Task.FromResult(id);
        }

        public Task<bool> TransitionAsync(WorkflowRunStateTransition request, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                if (_row is null || _row.ExecutionId != request.ExecutionId)
                    return Task.FromResult(false);
                if (_row.Status != request.FromStatus)
                    return Task.FromResult(false);
                if (request.ExpectedOwnedByReplicaId != null && _row.OwnedByReplicaId != request.ExpectedOwnedByReplicaId)
                    return Task.FromResult(false);

                var now = DateTimeOffset.UtcNow;
                _transitions.Enqueue(new TransitionInfo(request.FromStatus, request.ToStatus, request.OwnedByReplicaId, now));
                _row = _row with
                {
                    Status = request.ToStatus,
                    CurrentBlockPath = request.CurrentBlockPath,
                    VariablesJson = request.VariablesJson,
                    WaitUntilUtc = request.WaitUntilUtc,
                    OwnedByReplicaId = request.OwnedByReplicaId,
                    LastTransitionUtc = now
                };
                _lastTransitionTimeline.Enqueue(now);
            }
            return Task.FromResult(true);
        }

        public Task<bool> CompleteAsync(
            Guid executionId, WorkflowRunStateStatus terminalStatus, string? failureReason,
            CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                if (_row is { } r && r.ExecutionId == executionId)
                    _row = r with { Status = terminalStatus, OwnedByReplicaId = null };
            }
            return Task.FromResult(true);
        }

        public Task<WorkflowRunStateRow?> GetAsync(Guid executionId, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                return Task.FromResult(_row is { } r && r.ExecutionId == executionId ? r : null);
            }
        }
    }

    private sealed class PeerStealStateStore(string stealOwnerId) : IWorkflowRunStateStore
    {
        private readonly object _gate = new();
        private WorkflowRunStateRow? _row;
        private bool _stolen;

        public Guid RowId => _row?.ExecutionId ?? Guid.Empty;

        public int CompleteCalls { get; private set; }

        public int HeartbeatAttemptsAfterTheSteal { get; private set; }

        public int CommittedHeartbeatsByReplicaAlive { get; private set; }

        public Task<Guid> BeginAsync(WorkflowRunStateBegin request, CancellationToken cancellationToken)
        {
            var id = Guid.NewGuid();
            lock (_gate)
            {
                _row = new WorkflowRunStateRow
                {
                    ExecutionId = id,
                    WorkflowId = request.WorkflowId,
                    WorkflowVersion = request.WorkflowVersion,
                    Status = WorkflowRunStateStatus.Running,
                    VariablesJson = request.VariablesJson,
                    OwnedByReplicaId = request.OwnedByReplicaId,
                    LastTransitionUtc = DateTimeOffset.UtcNow
                };
            }
            return Task.FromResult(id);
        }

        public Task<bool> TransitionAsync(WorkflowRunStateTransition request, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                if (_row is null || _row.ExecutionId != request.ExecutionId)
                    return Task.FromResult(false);

                var isHeartbeat = request.FromStatus == WorkflowRunStateStatus.Sleeping
                               && request.ToStatus == WorkflowRunStateStatus.Sleeping;
                if (isHeartbeat && _stolen) HeartbeatAttemptsAfterTheSteal++;

                if (_row.Status != request.FromStatus)
                    return Task.FromResult(false);

                if (request.ExpectedOwnedByReplicaId != null
                    && _row.OwnedByReplicaId != request.ExpectedOwnedByReplicaId)
                {
                    return Task.FromResult(false);
                }

                if (isHeartbeat && request.OwnedByReplicaId == "replica-alive")
                    CommittedHeartbeatsByReplicaAlive++;

                _row = _row with
                {
                    Status = request.ToStatus,
                    CurrentBlockPath = request.CurrentBlockPath,
                    VariablesJson = request.VariablesJson,
                    WaitUntilUtc = request.WaitUntilUtc,
                    OwnedByReplicaId = request.OwnedByReplicaId,
                    LastTransitionUtc = DateTimeOffset.UtcNow
                };

                if (!_stolen && _row.Status == WorkflowRunStateStatus.Sleeping)
                {
                    _stolen = true;
                    _row = _row with { OwnedByReplicaId = stealOwnerId };
                }
            }
            return Task.FromResult(true);
        }

        public Task<bool> CompleteAsync(
            Guid executionId, WorkflowRunStateStatus terminalStatus, string? failureReason,
            CancellationToken cancellationToken)
        {
            lock (_gate) CompleteCalls++;
            return Task.FromResult(true);
        }

        public Task<bool> CompleteIfOwnedAsync(
            Guid executionId, string? ownedByReplicaId, WorkflowRunStateStatus terminalStatus, string? failureReason,
            CancellationToken cancellationToken)
        {
            lock (_gate) CompleteCalls++;
            return Task.FromResult(false);
        }

        public Task<WorkflowRunStateRow?> GetAsync(Guid executionId, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                return Task.FromResult(_row is { } r && r.ExecutionId == executionId ? r : null);
            }
        }
    }
}
