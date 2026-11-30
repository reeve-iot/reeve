using CmdScale.EntityFrameworkCore.TimescaleDB;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Helpers;
using Reeve.Application.Generations;
using Reeve.Cluster;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Helpers.Reconciling;
using Reeve.Infrastructure.Tests.Cluster.Generations;
using ReeveWorkflow.Core.Expressions;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Helpers;

[Collection("InfrastructureIntegration")]
public sealed class HelperEvaluationExclusionTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 2, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_replica_evaluating_a_helper_waits_for_the_one_already_writing_it_and_the_newer_value_wins()
    {
        var databaseName = nameof(A_replica_evaluating_a_helper_waits_for_the_one_already_writing_it_and_the_newer_value_wins);
        var helperId = await SeedAsync(databaseName, "${helper.source}");
        var state = new MutableState { Value = 1 };
        await using var services = BuildServices(databaseName, state);
        var first = NewWorker(services);
        var second = NewWorker(services);
        var (reached, release) = HoldAfterEvaluation(first);

        var request = new HelperEvaluationRequest(helperId, HelperTriggerSource.Device, Now);
        var older = first.ProcessRequestForTestAsync(request, CancellationToken.None);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
        state.Value = 2;
        var newer = second.ProcessRequestForTestAsync(request, CancellationToken.None);

        await WaitForLockWaiterAsync(databaseName);
        newer.IsCompleted.Should().BeFalse("the helper's row is locked until the replica that read the older state has written it");
        release.SetResult();
        await Task.WhenAll(older, newer).WaitAsync(TimeSpan.FromSeconds(30));

        (await StoredValueAsync(databaseName, helperId)).Should().Be("2");
    }

    [Fact]
    public async Task A_replica_that_waited_for_the_lock_evaluates_the_expression_saved_meanwhile()
    {
        var databaseName = nameof(A_replica_that_waited_for_the_lock_evaluates_the_expression_saved_meanwhile);
        var helperId = await SeedAsync(databaseName, "${helper.source}");
        var state = new MutableState { Value = 1 };
        await using var services = BuildServices(databaseName, state);
        var first = NewWorker(services);
        var second = NewWorker(services);
        var (reached, release) = HoldAfterEvaluation(first);

        var request = new HelperEvaluationRequest(helperId, HelperTriggerSource.Device, Now);
        var older = first.ProcessRequestForTestAsync(request, CancellationToken.None);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var waiting = second.ProcessRequestForTestAsync(request, CancellationToken.None);
        await WaitForLockWaiterAsync(databaseName);

        using (var edit = TestDbContextFactory.Create(databaseName, ensureFresh: false))
        {
            var row = await edit.Helpers.SingleAsync(h => h.Id == helperId);
            row.SetExpression("${helper.source} + 10", 0, Now);
            await edit.SaveChangesAsync();
        }

        state.Value = 2;
        release.SetResult();
        await Task.WhenAll(older, waiting).WaitAsync(TimeSpan.FromSeconds(30));

        (await StoredValueAsync(databaseName, helperId)).Should().Be("12",
            "the replica that waited evaluates the definition committed while it waited, not the one it saw before the lock");
    }

    private static async Task<Guid> SeedAsync(string databaseName, string expression)
    {
        var userId = Guid.NewGuid();
        var helperId = Guid.NewGuid();
        using var seed = TestDbContextFactory.Create(databaseName);
        await seed.SeedUserAsync(userId);
        var helper = new Helper(helperId, HelperType.ExpressionDerived, "lamp", "lamp", "null", "{}", null, userId, Now, resultType: "Number");
        helper.SetExpression(expression, 0, Now);
        seed.Helpers.Add(helper);
        await seed.SaveChangesAsync();
        return helperId;
    }

    private static ServiceProvider BuildServices(string databaseName, MutableState state)
    {
        var connectionString = TestDbContextFactory.ConnectionStringForTestDatabase(databaseName);
        return new ServiceCollection()
            .AddDbContext<ReeveDbContext>(options => options.UseNpgsql(connectionString).UseTimescaleDb())
            .AddSingleton<IHelperResolver>(state)
            .BuildServiceProvider();
    }

    private static (TaskCompletionSource Reached, TaskCompletionSource Release) HoldAfterEvaluation(HelperEvaluationWorker worker)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        worker.AfterEvaluationForTest = async _ =>
        {
            reached.SetResult();
            await release.Task;
        };
        return (reached, release);
    }

    private static async Task WaitForLockWaiterAsync(string databaseName)
    {
        using var db = TestDbContextFactory.Create(databaseName, ensureFresh: false);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            var waiting = await db.Database
                .SqlQueryRaw<long>("SELECT count(*) AS \"Value\" FROM pg_locks WHERE locktype = 'advisory' AND NOT granted")
                .SingleAsync();
            if (waiting > 0)
                return;
            await Task.Delay(20);
        }

        throw new TimeoutException("No session ever waited for the helper's advisory lock.");
    }

    private static async Task<string> StoredValueAsync(string databaseName, Guid helperId)
    {
        using var read = TestDbContextFactory.Create(databaseName, ensureFresh: false);
        return (await read.Helpers.AsNoTracking().SingleAsync(h => h.Id == helperId)).ValueJson;
    }

    private static HelperEvaluationWorker NewWorker(IServiceProvider services)
    {
        var queue = Substitute.For<IHelperEvaluationQueue>();
        var clock = new TestClock(Now);
        var generations = new FakeGenerationStore();
        generations.Publish((HelperReconciler.Type, HelperState.Load([], [])),
            (DeviceReconciler.Type, DeviceState.Load([], 1, 0)));
        var view = new HelperGraphView(generations,
            new HelperGraphs(queue, clock, NullLogger<HelperGraphs>.Instance));
        return new HelperEvaluationWorker(
            queue,
            services.GetRequiredService<IServiceScopeFactory>(),
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            clock,
            Options.Create(new HelpersOptions()),
            new InlineActionRunner(), view, new ServingPhase(),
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

    private sealed class MutableState : IHelperResolver
    {
        public volatile int Value;

        public ValueTask<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>> CheckAsync(
            IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>>(
                paths.ToDictionary(path => path, _ => new NamespacePathCheckAnswer(NamespacePathCheck.Yes, "Number")));

        public ValueTask<IReadOnlyDictionary<HelperPath, object?>> ReadAsync(
            IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyDictionary<HelperPath, object?>>(paths.ToDictionary(path => path, _ => (object?)(double)Value));
    }
}
