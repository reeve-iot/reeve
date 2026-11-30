using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Automations.Seams;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Hosting.Defaults;
using ReeveWorkflow.Debug;
using ReeveWorkflow.History;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowRetentionLeaderGateTests
{
    private const string VersionSweep = "version";
    private const string DebugSweep = "debug-session";
    private const string HistorySweep = "execution-history";

    private sealed record Subject(
        string LeaderLockKey, Func<CancellationToken, Task> UnderLeader, Func<CancellationToken, Task> Tick);

    private static Subject Build(string service, IServiceScopeFactory scopeFactory, IWorkflowRunLockProvider? lockProvider)
    {
        switch (service)
        {
            case VersionSweep:
                var version = new WorkflowVersionRetentionService(
                    scopeFactory,
                    Options.Create(new WorkflowRetentionOptions()),
                    TimeProvider.System,
                    lockProvider is null ? new SingleReplicaLeaderGate() : new LockedLeaderGate(lockProvider),
                    NullLogger<WorkflowVersionRetentionService>.Instance);
                return new Subject(
                    WorkflowVersionRetentionService.LeaderLockKey,
                    async ct => await version.CleanupUnderLeaderAsync(ct), async ct => await version.RunCleanupTickAsync(ct));
            case DebugSweep:
                var debug = new WorkflowDebugSessionRetentionService(
                    scopeFactory,
                    Options.Create(new WorkflowDebugOptions()),
                    TimeProvider.System,
                    lockProvider is null ? new SingleReplicaLeaderGate() : new LockedLeaderGate(lockProvider),
                    Substitute.For<IWorkflowDebugBlobStore>(),
                    NullLogger<WorkflowDebugSessionRetentionService>.Instance);
                return new Subject(
                    WorkflowDebugSessionRetentionService.LeaderLockKey,
                    async ct => await debug.SweepUnderLeaderAsync(ct), async ct => await debug.RunSweepTickAsync(ct));
            default:
                var history = new WorkflowExecutionHistoryRetentionService(
                    scopeFactory,
                    Options.Create(new WorkflowRetentionOptions()),
                    TimeProvider.System,
                    lockProvider is null ? new SingleReplicaLeaderGate() : new LockedLeaderGate(lockProvider),
                    NullLogger<WorkflowExecutionHistoryRetentionService>.Instance);
                return new Subject(
                    WorkflowExecutionHistoryRetentionService.LeaderLockKey,
                    async ct => await history.SweepUnderLeaderAsync(ct), async ct => await history.RunSweepTickAsync(ct));
        }
    }

    private static IServiceScopeFactory ScopeFactoryReturningBareScope()
    {
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(_ =>
        {
            var scope = Substitute.For<IServiceScope>();
            scope.ServiceProvider.Returns(Substitute.For<IServiceProvider>());
            return scope;
        });
        return scopeFactory;
    }

    [Theory]
    [InlineData(VersionSweep)]
    [InlineData(DebugSweep)]
    [InlineData(HistorySweep)]
    public async Task Non_leader_does_not_open_a_scope(string service)
    {
        var lockProvider = Substitute.For<IWorkflowRunLockProvider>();
        lockProvider.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IWorkflowRunLock?>(null));
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var subject = Build(service, scopeFactory, lockProvider);

        await subject.UnderLeader(CancellationToken.None);

        scopeFactory.DidNotReceive().CreateScope();
        await lockProvider.Received(1).TryAcquireAsync(subject.LeaderLockKey, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(VersionSweep)]
    [InlineData(DebugSweep)]
    public async Task Leader_opens_a_scope_and_releases_the_lock(string service)
    {
        var leaderLock = Substitute.For<IWorkflowRunLock>();
        var lockProvider = Substitute.For<IWorkflowRunLockProvider>();
        lockProvider.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IWorkflowRunLock?>(leaderLock));
        var scopeFactory = ScopeFactoryReturningBareScope();
        var subject = Build(service, scopeFactory, lockProvider);

        await subject.UnderLeader(CancellationToken.None);

        scopeFactory.Received(1).CreateScope();
        await leaderLock.Received().DisposeAsync();
    }

    [Fact]
    public async Task Single_replica_without_a_lock_provider_still_sweeps()
    {
        var scopeFactory = ScopeFactoryReturningBareScope();
        var subject = Build(VersionSweep, scopeFactory, lockProvider: null);

        await subject.UnderLeader(CancellationToken.None);

        scopeFactory.Received(1).CreateScope();
    }

    [Theory]
    [InlineData(VersionSweep)]
    [InlineData(DebugSweep)]
    [InlineData(HistorySweep)]
    public async Task Retention_tick_does_not_propagate_a_transient_lock_acquisition_fault(string service)
    {
        var lockProvider = Substitute.For<IWorkflowRunLockProvider>();
        lockProvider.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<IWorkflowRunLock?>(
                new InvalidOperationException("transient DB fault (stand-in for Npgsql 57P01)")));
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var subject = Build(service, scopeFactory, lockProvider);

        var tick = async () => await subject.Tick(CancellationToken.None);

        await tick.Should().NotThrowAsync("a retention tick must never crash the host on a transient DB fault");
        scopeFactory.DidNotReceive().CreateScope();
    }
}
