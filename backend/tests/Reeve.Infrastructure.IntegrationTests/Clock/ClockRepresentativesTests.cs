using CmdScale.EntityFrameworkCore.TimescaleDB;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Helpers;
using Reeve.Application.Generations;
using Reeve.Cluster;
using Reeve.Application.Auditing;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Helpers.Reconciling;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Tests.Cluster.Generations;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.IntegrationTests.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Debug;

namespace Reeve.Infrastructure.IntegrationTests.Clock;

[Collection("InfrastructureIntegration")]
public sealed class ClockRepresentativesTests
{
    private static readonly DateTimeOffset FixedInstant =
        new(2001, 2, 3, 4, 5, 6, TimeSpan.Zero);

    [Fact]
    public async Task HelperEvaluationWorker_now_interpolation_reads_injected_clock()
    {
        var clock = new TestClock(FixedInstant);
        var worker = BuildHelperWorker(clock);

        await using var db = await TestDbContextFactory.CreateAsync();

        var context = await worker.BuildExpressionContextForTestAsync(
            db,
            resolver: null,
            referencedDeviceNames: new HashSet<string>(StringComparer.Ordinal),
            expressionBody: "${now.epoch}",
            CancellationToken.None);

        (await Evaluate("${now.epoch}", context)).Should().Be(FixedInstant.ToUnixTimeSeconds());
        (await Evaluate("${now.year}", context)).Should().Be(2001L);
    }

    private static async Task<object?> Evaluate(string expression, HelperExpressionScope scope)
    {
        var typed = ExpressionTyper.Type(expression, scope.Typing);
        typed.Tree.Should().NotBeNull();
        return TypedExpressionEvaluator.Evaluate(typed.Tree!, await scope.EvaluationAsync(typed.Tree!, CancellationToken.None));
    }

    private static HelperEvaluationWorker BuildHelperWorker(ISystemClock clock)
    {
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var stateFeed = new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance);
        var options = Options.Create(new HelpersOptions());
        var queue = Substitute.For<IHelperEvaluationQueue>();
        var generations = new FakeGenerationStore();
        generations.Publish((HelperReconciler.Type, HelperState.Load([], [])),
            (DeviceReconciler.Type, DeviceState.Load([], 1, 0)));
        var graphs = new HelperGraphs(queue, clock, NullLogger<HelperGraphs>.Instance);
        return new HelperEvaluationWorker(
            queue,
            scopeFactory,
            stateFeed,
            clock,
            options,
            new InlineActionRunner(),
            new HelperGraphView(generations, graphs),
            new ServingPhase(),
            new HelperTypedTreeCache(), HomeConfigs.Default, NullLogger<HelperEvaluationWorker>.Instance);
    }

    private sealed class InlineActionRunner : IConfigActionRunner
    {
        public async Task<bool> TryRunAsync(Func<CancellationToken, Task> action, CancellationToken cancellationToken)
        {
            await action(cancellationToken);
            return true;
        }
    }

    private sealed class ServingPhase : IReplicaPhase
    {
        public ReplicaPhase Current => ReplicaPhase.Serving;
        public Task<ReplicaPhase> WaitForChangeAsync(ReplicaPhase seen, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    [Fact]
    public async Task WorkflowDebugSessionService_CreateAsync_stamps_created_from_injected_clock()
    {
        var clock = new TestClock(FixedInstant);
        var databaseName = nameof(WorkflowDebugSessionService_CreateAsync_stamps_created_from_injected_clock);
        await using var db = await TestDbContextFactory.CreateAsync(databaseName);
        var (userId, workflowId) = await SeedWorkflowAsync(db);

        var svc = CreateDebugService(db, databaseName, clock);

        var response = await svc.CreateAsync(workflowId, userId);

        response.CreatedAtUtc.Should().Be(FixedInstant);
    }

    private static WorkflowDebugSessionService CreateDebugService(
        ReeveDbContext db, string databaseName, ISystemClock clock)
    {
        var connectionString = TestDbContextFactory.ConnectionStringForTestDatabase(databaseName);
        var provider = TestObjectStorageProviderHelpers.CreateProvider(new DatabaseObjectStorageBackend(
            db,
            new ObjectStorageEncryptor(TestDbContextFactory.DataProtectionProvider),
            BackendCapReader.CreateForTests()));

        var services = new ServiceCollection();
        services.AddDbContext<ReeveDbContext>(opts => opts.UseNpgsql(connectionString).UseTimescaleDb());
        services.AddWorkflowContextOver(connectionString);
        services.AddScoped<IObjectStorageProvider>(_ => provider);
        services.AddScoped(_ => Substitute.For<IAuditWriter>());
        var sp = services.BuildServiceProvider();
        var scopeFactory = sp.GetRequiredService<IServiceScopeFactory>();

        var notifier = Substitute.For<IWorkflowDebugNotifier>();
        var debugOptions = Options.Create(new WorkflowDebugOptions());
        return new WorkflowDebugSessionService(
            scopeFactory,
            notifier,
            TestDomainMetrics.CreateWorkflowMetrics(),
            Substitute.For<ReeveWorkflow.Core.Hosting.IWorkflowAuditSink>(),
            new ScopeBlobStore(scopeFactory),
            debugOptions,
            NullLogger<WorkflowDebugSessionService>.Instance,
            new ReeveWorkflowClock(clock));
    }

    private static async Task<(Guid UserId, Guid WorkflowId)> SeedWorkflowAsync(ReeveDbContext db)
    {
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Test Workflow", null, "{}", null, null, true, userId, FixedInstant, null);
        await db.SeedWorkflowAsync(workflow);
        return (userId, workflow.Id);
    }

    private sealed class ScopeBlobStore(IServiceScopeFactory scopeFactory) : IWorkflowDebugBlobStore
    {
        public async Task PutBytesAsync(string key, byte[] content, CancellationToken cancellationToken = default)
        {
            using var scope = scopeFactory.CreateScope();
            await Storage(scope).PutBytesAsync(key, content, options: null, cancellationToken);
        }

        public async Task<byte[]?> GetBytesAsync(string key, CancellationToken cancellationToken = default)
        {
            using var scope = scopeFactory.CreateScope();
            return await Storage(scope).GetBytesAsync(key, cancellationToken);
        }

        public async Task DeleteAsync(string key, CancellationToken cancellationToken = default)
        {
            using var scope = scopeFactory.CreateScope();
            await Storage(scope).DeleteAsync(key, cancellationToken);
        }

        private static Reeve.PluginAbstractions.ObjectStorage.IObjectStorage Storage(IServiceScope scope) =>
            scope.ServiceProvider.GetRequiredService<IObjectStorageProvider>().ForCore("workflow-debug");
    }
}
