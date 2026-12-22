using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Xunit;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class FireDedupGateTests
{
    [Fact]
    public async Task Parallel_multi_replica_collapses_duplicate_fire_key()
    {
        var dedup = Substitute.For<IWorkflowFireDedup>();
        dedup.TryClaimFireAsync("state:devA|obs:X", Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
             .Returns(true, false);

        await using var h = await EngineTestHarness.CreateAsync(WorkflowMode.Parallel, dedup, isMultiReplica: true);

        await h.Engine.ExecuteAsync(h.WorkflowId, new ReeveWorkflow.Abstractions.WorkflowFire { DedupKey = "state:devA|obs:X" }, null, cancellationToken: CancellationToken.None);
        await h.Engine.ExecuteAsync(h.WorkflowId, new ReeveWorkflow.Abstractions.WorkflowFire { DedupKey = "state:devA|obs:X" }, null, cancellationToken: CancellationToken.None);

        h.RunCount.Should().Be(1, "the duplicate fire of the same physical event was collapsed");
    }

    [Fact]
    public async Task Parallel_admits_a_later_genuinely_new_key()
    {
        var dedup = Substitute.For<IWorkflowFireDedup>();
        dedup.TryClaimFireAsync(Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
             .Returns(true);

        await using var h = await EngineTestHarness.CreateAsync(WorkflowMode.Parallel, dedup, isMultiReplica: true);

        await h.Engine.ExecuteAsync(h.WorkflowId, new ReeveWorkflow.Abstractions.WorkflowFire { DedupKey = "state:devA|obs:X" }, null, cancellationToken: CancellationToken.None);
        await h.Engine.ExecuteAsync(h.WorkflowId, new ReeveWorkflow.Abstractions.WorkflowFire { DedupKey = "state:devA|obs:Y" }, null, cancellationToken: CancellationToken.None);

        h.RunCount.Should().Be(2, "two genuinely-distinct events both run");
    }

    [Fact]
    public async Task Single_mode_never_consults_the_gate()
    {
        var dedup = Substitute.For<IWorkflowFireDedup>();
        await using var h = await EngineTestHarness.CreateAsync(WorkflowMode.Single, dedup, isMultiReplica: true);

        await h.Engine.ExecuteAsync(h.WorkflowId, new ReeveWorkflow.Abstractions.WorkflowFire { DedupKey = "state:devA|obs:X" }, null, cancellationToken: CancellationToken.None);

        await dedup.DidNotReceive().TryClaimFireAsync(Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Single_replica_never_consults_the_gate()
    {
        var dedup = Substitute.For<IWorkflowFireDedup>();
        await using var h = await EngineTestHarness.CreateAsync(WorkflowMode.Parallel, dedup, isMultiReplica: false);

        await h.Engine.ExecuteAsync(h.WorkflowId, new ReeveWorkflow.Abstractions.WorkflowFire { DedupKey = "state:devA|obs:X" }, null, cancellationToken: CancellationToken.None);

        await dedup.DidNotReceive().TryClaimFireAsync(Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Parallel_start_refused_as_unanswered_keeps_its_fire_claim_for_the_dedup_window()
    {
        const string key = "state:devA|obs:X";
        var dedup = new WindowedFireDedup();
        var blocks = new FaultingBlocks();
        await using var h = await EngineTestHarness.CreateAsync(
            WorkflowMode.Parallel, dedup, isMultiReplica: true, compilerBlocks: blocks);

        blocks.Faulting = true;
        var refused = async () => await h.Engine.ExecuteAsync(
            h.WorkflowId, new ReeveWorkflow.Abstractions.WorkflowFire { DedupKey = key }, null, cancellationToken: CancellationToken.None);
        await refused.Should().ThrowAsync<ReeveWorkflow.Core.Compilation.WorkflowCompilationUnansweredException>();
        var claim = dedup.Claims.Should().ContainSingle().Subject;
        claim.Key.Should().Be(key);
        var window = claim.Window;

        blocks.Faulting = false;
        dedup.Advance(window - TimeSpan.FromSeconds(1));
        await h.Engine.ExecuteAsync(h.WorkflowId, new ReeveWorkflow.Abstractions.WorkflowFire { DedupKey = key }, null, cancellationToken: CancellationToken.None);
        h.RunCount.Should().Be(0, "a retry of the same key inside the window is dropped as a duplicate, not started");
        (await h.RefusedRowsAsync()).Should().Be(1, "the dropped retry leaves no row of its own");

        await h.Engine.ExecuteAsync(h.WorkflowId, new ReeveWorkflow.Abstractions.WorkflowFire { DedupKey = key + "|retry" }, null, cancellationToken: CancellationToken.None);
        h.RunCount.Should().Be(1, "a retry under a new key starts");

        dedup.Advance(TimeSpan.FromSeconds(2));
        await h.Engine.ExecuteAsync(h.WorkflowId, new ReeveWorkflow.Abstractions.WorkflowFire { DedupKey = key }, null, cancellationToken: CancellationToken.None);
        h.RunCount.Should().Be(2, "the same key starts once the window has passed");
    }

    [Fact]
    public async Task With_every_fire_new_a_repeated_key_starts_again()
    {
        await using var h = await EngineTestHarness.CreateAsync(WorkflowMode.Parallel, new EveryFireIsNew(), isMultiReplica: true);

        await h.Engine.ExecuteAsync(h.WorkflowId, new ReeveWorkflow.Abstractions.WorkflowFire { DedupKey = "state:devA|obs:X" }, null, cancellationToken: CancellationToken.None);
        await h.Engine.ExecuteAsync(h.WorkflowId, new ReeveWorkflow.Abstractions.WorkflowFire { DedupKey = "state:devA|obs:X" }, null, cancellationToken: CancellationToken.None);

        h.RunCount.Should().Be(2);
    }

    private sealed class WindowedFireDedup : IWorkflowFireDedup
    {
        private readonly Dictionary<string, DateTimeOffset> _heldUntil = [];
        private DateTimeOffset _now = new(2026, 9, 28, 12, 0, 0, TimeSpan.Zero);

        public List<(string Key, TimeSpan Window)> Claims { get; } = [];

        public void Advance(TimeSpan by) => _now += by;

        public Task<bool> TryClaimFireAsync(string fireKey, TimeSpan window, CancellationToken cancellationToken)
        {
            lock (_heldUntil)
            {
                if (_heldUntil.TryGetValue(fireKey, out var until) && until > _now)
                    return Task.FromResult(false);
                _heldUntil[fireKey] = _now + window;
                Claims.Add((fireKey, window));
                return Task.FromResult(true);
            }
        }

        public string Fingerprint(string fireKey) => fireKey.GetHashCode().ToString("x");
    }

    private sealed class FaultingBlocks : IWorkflowBlocks
    {
        private int _changes;
        private volatile bool _faulting;

        public bool Faulting
        {
            get => _faulting;
            set
            {
                _faulting = value;
                Interlocked.Increment(ref _changes);
            }
        }

        public string Generation => Volatile.Read(ref _changes).ToString(System.Globalization.CultureInfo.InvariantCulture);

        public IWorkflowBlockFactory? Find(string blockTypeId) => Catalogue().FirstOrDefault(
            factory => string.Equals(factory.BlockTypeId, blockTypeId, StringComparison.OrdinalIgnoreCase));

        public bool ContainsPrivilegedBlock(string? definitionJson) => false;

        public IReadOnlyCollection<IWorkflowBlockFactory> GetAll() => Catalogue();

        public WorkflowBlockRegistry? Inner { get; set; }

        private IReadOnlyCollection<IWorkflowBlockFactory> Catalogue() => _faulting
            ? throw new TimeoutException("the catalogue did not answer")
            : Inner!.GetAll();
    }

    private sealed class EngineTestHarness : IAsyncDisposable
    {
        public required WorkflowEngine Engine { get; init; }
        public required Guid WorkflowId { get; init; }
        public required CountingPlugin CountingPluginInstance { get; init; }
        public int RunCount => CountingPluginInstance.Invocations;

        public required Func<ReeveDbContext> NewDb { get; init; }

        public async Task<int> RefusedRowsAsync()
        {
            await using var db = NewDb();
            return await db.WorkflowStore().WorkflowExecutionLogs.CountAsync(row => row.FailureReason != null);
        }

        public static async Task<EngineTestHarness> CreateAsync(
            WorkflowMode mode, IWorkflowFireDedup dedup, bool isMultiReplica, FaultingBlocks? compilerBlocks = null)
        {
            var dbName = Guid.NewGuid().ToString();
            ReeveDbContext NewDb() =>
                new(new DbContextOptionsBuilder<ReeveDbContext>()
                    .UseInMemoryDatabase(dbName)
                    .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
                    .Options);

            var scopeFactory = Substitute.For<IServiceScopeFactory>();
            scopeFactory.CreateScope().Returns(_ =>
            {
                var scope = Substitute.For<IServiceScope>();
                var sp = Substitute.For<IServiceProvider>();
                WorkflowContextForTests.ServedBy(sp, NewDb());
                scope.ServiceProvider.Returns(sp);
                return scope;
            });

            var userId = Guid.NewGuid();
            var workflowId = Guid.NewGuid();
            await using (var seed = NewDb())
            {
                seed.Users.Add(new User(userId, $"u_{userId:N}", "Test", null, UserStatus.Active, false));
                await seed.SaveChangesAsync();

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

                var workflow = SeededWorkflow.New(workflowId, "FireDedupTest", null,
                    definition, null, null, true, userId, DateTimeOffset.UtcNow);
                workflow.ConfigureConcurrency(mode, maxConcurrentRuns: 4, maxQueuedRuns: 0,
                    WorkflowOverflowBehavior.Drop, DateTimeOffset.UtcNow);

#pragma warning disable CS0618
                var version = new WorkflowVersion(Guid.NewGuid(), workflow.Id, 1,
                    workflow.SeededDefinition(), workflow.SeededInputParameters(),
                    workflow.SeededOutputParameters(),
#pragma warning restore CS0618
                    userId, DateTimeOffset.UtcNow, isPublished: true, publishedAtUtc: DateTimeOffset.UtcNow);

                seed.WorkflowStore().Workflows.Add(workflow);
                await seed.SaveBothAsync();
                workflow.SetCurrentVersion(version, DateTimeOffset.UtcNow);
                seed.WorkflowStore().WorkflowVersions.Add(version);
                await seed.SaveBothAsync();
            }

            var countingPlugin = new CountingPlugin();

            var countingFactory = SubstituteBlockFactory.Create();
            countingFactory.BlockTypeId.Returns("counting-block");
            countingFactory.DisplayName.Returns("Counting");
            countingFactory.Description.Returns("Counting");
            countingFactory.Category.Returns("Test");
            countingFactory.Inputs.Returns(Array.Empty<BlockPortDefinition>());
            countingFactory.Outputs.Returns(Array.Empty<BlockPortDefinition>());
            countingFactory.Create().Returns(countingPlugin);

            var blockRegistry = new WorkflowBlockRegistry([countingFactory], [], true);
            if (compilerBlocks is not null)
                compilerBlocks.Inner = blockRegistry;

            var options = Options.Create(new WorkflowOptions());

            var engine = TestWorkflowEngine.Create(
                scopeFactory,
                blockRegistry,
                NullLoggerFactory.Instance,
                TestDomainMetrics.Create(),
                Substitute.For<IWorkflowExecutionNotifier>(),
                options,
                isMultiReplica: isMultiReplica,
                fireDedup: dedup,
                compilerBlocks: compilerBlocks);

            return new EngineTestHarness
            {
                Engine = engine,
                NewDb = NewDb,
                WorkflowId = workflowId,
                CountingPluginInstance = countingPlugin
            };
        }

        public ValueTask DisposeAsync()
        {
            Engine.Dispose();
            return ValueTask.CompletedTask;
        }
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
}
