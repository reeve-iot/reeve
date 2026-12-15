using System.Collections.Concurrent;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Automations;
using Reeve.Application.Workflows;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions;
using Xunit;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Execution;
using Reeve.Tests.Shared;
using Reeve.Infrastructure.Tests.Plugins;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowEngineParallelStateRowTests : IDisposable
{
    private readonly ILoggerFactory _loggerFactory = Substitute.For<ILoggerFactory>();
    private readonly IServiceScopeFactory _scopeFactory = Substitute.For<IServiceScopeFactory>();
    private readonly IWorkflowExecutionNotifier _notifier = Substitute.For<IWorkflowExecutionNotifier>();
    private readonly string _dbName = Guid.NewGuid().ToString();
    private readonly ReeveDbContext _db;

    public WorkflowEngineParallelStateRowTests()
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

    private async Task<Workflow> SeedParallelWorkflowAsync(
        Guid userId,
        string definitionJson,
        int maxConcurrentRuns = 2)
    {
        var workflow = SeededWorkflow.New(
            Guid.NewGuid(), "ParallelTest", null,
            definitionJson, null, null, true, userId, DateTimeOffset.UtcNow);

        workflow.ConfigureConcurrency(
            WorkflowMode.Parallel, maxConcurrentRuns,
            maxQueuedRuns: 0, WorkflowOverflowBehavior.Drop,
            DateTimeOffset.UtcNow);

        var version = new WorkflowVersion(
            Guid.NewGuid(), workflow.Id, 1, workflow.SeededDefinition(),
            workflow.SeededInputParameters(), workflow.SeededOutputParameters(),
            userId, DateTimeOffset.UtcNow, isPublished: true, publishedAtUtc: DateTimeOffset.UtcNow);

        _db.WorkflowStore().Workflows.Add(workflow);
        await _db.SaveBothAsync();

        workflow.SetCurrentVersion(version, DateTimeOffset.UtcNow);
        _db.WorkflowStore().WorkflowVersions.Add(version);
        await _db.SaveBothAsync();

        return workflow;
    }

    [Fact]
    public async Task ParallelRuns_each_transition_only_their_own_state_row()
    {
        var userId = Guid.NewGuid();
        SeedUser(userId);

        var barrier = new SemaphoreSlim(0, 2);

        var definition = JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new { id = "__workflow_input__", blockTypeId = "WorkflowInput" },
                new { id = "nodeA", blockTypeId = "barrier-block" },
                new { id = "nodeB", blockTypeId = "fast-block" }
            },
            edges = new[]
            {
                new
                {
                    id = "c0", sourceNodeId = "__workflow_input__", targetNodeId = "nodeA",
                    mappings = Array.Empty<object>()
                },
                new
                {
                    id = "c1", sourceNodeId = "nodeA", targetNodeId = "nodeB",
                    mappings = Array.Empty<object>()
                }
            }
        });

        var workflow = await SeedParallelWorkflowAsync(userId, definition, maxConcurrentRuns: 2);

        var trackingStore = new TrackingStateStore();

        var barrierPlugin = Substitute.For<IWorkflowBlockPlugin>();
        barrierPlugin
            .ExecuteAsync(
                Arg.Any<IReadOnlyDictionary<string, object?>>(),
                Arg.Any<WorkflowBlockContext>(),
                Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await barrier.WaitAsync();
                return (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>();
            });

        var barrierFactory = Substitute.For<IWorkflowBlockFactory>();
        barrierFactory.BlockTypeId.Returns("barrier-block");
        barrierFactory.DisplayName.Returns("Barrier");
        barrierFactory.Create().Returns(barrierPlugin);

        var fastPlugin = Substitute.For<IWorkflowBlockPlugin>();
        fastPlugin
            .ExecuteAsync(
                Arg.Any<IReadOnlyDictionary<string, object?>>(),
                Arg.Any<WorkflowBlockContext>(),
                Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, object?>());

        var fastFactory = Substitute.For<IWorkflowBlockFactory>();
        fastFactory.BlockTypeId.Returns("fast-block");
        fastFactory.DisplayName.Returns("Fast");
        fastFactory.Create().Returns(fastPlugin);

        var registry = new WorkflowBlockRegistry([barrierFactory, fastFactory], [], true);
        var engine = TestWorkflowEngine.Create(
            _scopeFactory, registry, _loggerFactory,
            TestDomainMetrics.Create(), _notifier,
            Options.Create(new WorkflowOptions()),
            runState: trackingStore);

        var run1 = engine.ExecuteAsync(workflow.Id, null, null);
        var run2 = engine.ExecuteAsync(workflow.Id, null, null);

        await Spin.UntilAsync(() => trackingStore.BeginCount >= 2);

        trackingStore.BeginCount.Should().Be(2, "both runs must have called BeginAsync before we release the barrier");

        barrier.Release(2);

        await Task.WhenAll(run1, run2);

        var beginIds = trackingStore.BeginIds.ToHashSet();
        beginIds.Should().HaveCount(2, "two distinct BeginAsync ids must exist, one per run");

        trackingStore.Transitions.Should().NotBeEmpty(
            "the two checks below walk this list, and a run that wrote no row at all passes both of them "
            + "while proving nothing about which row it would have written");

        foreach (var (executionId, targetId, _, _) in trackingStore.Transitions)
        {
            beginIds.Should().Contain(targetId,
                $"TransitionAsync for engine execution {executionId} wrote to state row {targetId} " +
                "which was never created by BeginAsync — cross-run contamination detected");
        }

        var transitionsByBeginId = trackingStore.Transitions
            .GroupBy(t => t.TargetStateId)
            .ToDictionary(g => g.Key, g => g.Select(t => t.EngineExecutionId).Distinct().ToList());

        foreach (var (beginId, writers) in transitionsByBeginId)
        {
            writers.Should().HaveCount(1,
                $"state row {beginId} should be written by exactly one engine execution, " +
                "but was written by {0} distinct executions — cross-run contamination detected",
                writers.Count);
        }
    }

    private sealed record TransitionRecord(
        Guid EngineExecutionId,
        Guid TargetStateId,
        WorkflowRunStateStatus ToStatus = WorkflowRunStateStatus.Running,
        string? WaitForEventKey = null);

    private sealed class TrackingStateStore : IWorkflowRunStateStore
    {
        private readonly ConcurrentBag<Guid> _beginIds = [];

        private readonly ConcurrentDictionary<Guid, string?> _owners = new();

        private readonly ConcurrentBag<TransitionRecord> _transitions = [];

        public int BeginCount => _beginIds.Count;
        public IEnumerable<Guid> BeginIds => _beginIds;
        public IEnumerable<TransitionRecord> Transitions => _transitions;

        public Task<Guid> BeginAsync(WorkflowRunStateBegin request, CancellationToken cancellationToken)
        {
            var id = Guid.NewGuid();
            _beginIds.Add(id);
            _owners[id] = request.OwnedByReplicaId;
            return Task.FromResult(id);
        }

        public Task<bool> TransitionAsync(WorkflowRunStateTransition request, CancellationToken cancellationToken)
        {
            if (request.ExpectedOwnedByReplicaId is { } expected
                && _owners.GetValueOrDefault(request.ExecutionId) != expected)
                return Task.FromResult(false);

            _owners[request.ExecutionId] = request.OwnedByReplicaId;
            _transitions.Add(new TransitionRecord(
                Guid.Empty, request.ExecutionId, request.ToStatus, request.WaitForEventKey));
            return Task.FromResult(true);
        }

        public Task<bool> CompleteAsync(
            Guid executionId, WorkflowRunStateStatus terminalStatus, string? failureReason,
            CancellationToken cancellationToken)
            => Task.FromResult(true);

        public Task<WorkflowRunStateRow?> GetAsync(Guid executionId, CancellationToken cancellationToken)
        {
            var row = new WorkflowRunStateRow
            {
                ExecutionId = executionId,
                WorkflowId = Guid.Empty,
                WorkflowVersion = 1,
                Status = WorkflowRunStateStatus.Running,
                VariablesJson = "{}",
                OwnedByReplicaId = _owners.GetValueOrDefault(executionId),
                LastTransitionUtc = DateTimeOffset.UtcNow
            };
            return Task.FromResult<WorkflowRunStateRow?>(row);
        }

    }
}
