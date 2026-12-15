using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Automations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using Xunit;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Execution;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

public sealed class WorkflowClusterSeamReachTests : IAsyncLifetime, IClassFixture<PostgresContainerFixture>
{
    private string _dbName = null!;
    private Guid _userId;
    private Guid _workflowId;

    public WorkflowClusterSeamReachTests(PostgresContainerFixture pgFixture)
    {
        _ = pgFixture;
    }

    public async ValueTask InitializeAsync()
    {
        _dbName = nameof(WorkflowClusterSeamReachTests) + Guid.NewGuid().ToString("N");
        _userId = Guid.NewGuid();
        _workflowId = Guid.NewGuid();

        var db = TestDbContextFactory.Create(_dbName);
        db.SeedUser(_userId);

        var definition = JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new { id = "__workflow_input__", blockTypeId = "WorkflowInput" },
                new { id = "n1", blockTypeId = "counting-block" }
            },
            edges = new[]
            {
                new { id = "c0", sourceNodeId = "__workflow_input__", targetNodeId = "n1", mappings = Array.Empty<object>() }
            }
        });

        var workflow = SeededWorkflow.New(_workflowId, "SeamReach", null,
            definition, null, null, true, _userId, DateTimeOffset.UtcNow);
        workflow.ConfigureConcurrency(WorkflowMode.Single, maxConcurrentRuns: 1, maxQueuedRuns: 0,
            WorkflowOverflowBehavior.Drop, DateTimeOffset.UtcNow);

#pragma warning disable CS0618
        var version = new WorkflowVersion(Guid.NewGuid(), workflow.Id, 1,
            workflow.SeededDefinition(), workflow.SeededInputParameters(),
            workflow.SeededOutputParameters(),
#pragma warning restore CS0618
            _userId, DateTimeOffset.UtcNow, isPublished: true, publishedAtUtc: DateTimeOffset.UtcNow);

        db.WorkflowStore().Workflows.Add(workflow);
        await db.SaveBothAsync();
        workflow.SetCurrentVersion(version, DateTimeOffset.UtcNow);
        db.WorkflowStore().WorkflowVersions.Add(version);
        await db.SaveBothAsync();
        await db.DisposeAsync();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task A_run_asks_the_cluster_run_lock_the_host_named()
    {
        var runLock = new RecordingRunLockProvider();
        var (engine, plugin) = BuildReplica(runLock, new RecordingRestartSignal());

        await engine.ExecuteAsync(_workflowId, fire: null, inputParameters: null,
            cancellationToken: CancellationToken.None);

        plugin.Invocations.Should().Be(1, "the run has to reach the block for the admission before it to mean anything");
        runLock.Acquisitions.Should().BeGreaterThan(0,
            "a Single-mode run on a replica with peers is admitted through the cluster lock, so a seam that "
            + "never reaches the coordinator leaves the budget enforced once per replica and says nothing");
        engine.Dispose();
    }

    [Fact]
    public async Task A_coordinator_listens_on_the_restart_signal_the_host_named()
    {
        var restart = new RecordingRestartSignal();
        var (engine, _) = BuildReplica(new RecordingRunLockProvider(), restart);

        await engine.ExecuteAsync(_workflowId, fire: null, inputParameters: null,
            cancellationToken: CancellationToken.None);

        restart.Subscriptions.Should().BeGreaterThan(0,
            "a coordinator that never subscribed cannot hear a peer's Restart, and the run it should have "
            + "superseded carries on with nothing logged");
        engine.Dispose();
    }

    private (WorkflowEngine Engine, CountingPlugin Plugin) BuildReplica(
        IWorkflowRunLockProvider runLock, IWorkflowClusterSignal clusterSignal)
    {
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(_ =>
        {
            var scope = Substitute.For<IServiceScope>();
            var sp = Substitute.For<IServiceProvider>();
            WorkflowContextForTests.ServedBy(
                sp, TestDbContextFactory.Create(_dbName, ensureFresh: false, ensureCreated: false));
            scope.ServiceProvider.Returns(sp);
            return scope;
        });

        var plugin = new CountingPlugin();
        var factory = Substitute.For<IWorkflowBlockFactory>();
        factory.BlockTypeId.Returns("counting-block");
        factory.DisplayName.Returns("Counting");
        factory.Description.Returns("Counting");
        factory.Category.Returns("Test");
        factory.Inputs.Returns(Array.Empty<BlockPortDefinition>());
        factory.Outputs.Returns(Array.Empty<BlockPortDefinition>());
        factory.Create().Returns(plugin);

        var engine = TestWorkflowEngine.Create(
            scopeFactory,
            new WorkflowBlockRegistry([factory], [], true),
            NullLoggerFactory.Instance,
            new Reeve.Infrastructure.Automations.Seams.ReeveWorkflowMetrics(TestDomainMetrics.Create()),
            Substitute.For<IWorkflowExecutionNotifier>(),
            Options.Create(new WorkflowOptions()),
            isMultiReplica: true,
            runLock: runLock,
            clusterSignal: clusterSignal);

        return (engine, plugin);
    }

    private sealed class CountingPlugin : IWorkflowBlockPlugin
    {
        private int _invocations;

        public int Invocations => Volatile.Read(ref _invocations);

        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs,
            WorkflowBlockContext context,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _invocations);
            return Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>());
        }
    }

    private sealed class RecordingRunLockProvider : IWorkflowRunLockProvider
    {
        private int _acquisitions;

        public int Acquisitions => Volatile.Read(ref _acquisitions);

        public Task<IWorkflowRunLock?> TryAcquireAsync(string lockKey, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _acquisitions);
            return Task.FromResult<IWorkflowRunLock?>(new HeldLock());
        }

        private sealed class HeldLock : IWorkflowRunLock
        {
            public Task<bool> IsValidAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingRestartSignal : IWorkflowClusterSignal
    {
        private int _subscriptions;

        public int Subscriptions => Volatile.Read(ref _subscriptions);

        public Task PublishAsync(
            string channel, Guid id, string? payload = null, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public IDisposable Subscribe(string channel, Func<Guid, string?, CancellationToken, Task> handler)
        {
            Interlocked.Increment(ref _subscriptions);
            return new Unsubscribe();
        }

        private sealed class Unsubscribe : IDisposable
        {
            public void Dispose() { }
        }
    }
}
