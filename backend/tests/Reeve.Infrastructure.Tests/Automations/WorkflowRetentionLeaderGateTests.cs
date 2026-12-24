using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Locks;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Hosting.Defaults;
using ReeveWorkflow.History;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowRetentionLeaderGateTests
{
    private const string VersionSweep = "version";
    private const string HistorySweep = "execution-history";

    private sealed record Subject(
        string LeaderLockKey, Func<CancellationToken, Task> UnderLeader, Func<CancellationToken, Task> Tick);

    private static Subject Build(string service, IServiceScopeFactory scopeFactory, ISessionLocks? locks)
    {
        switch (service)
        {
            case VersionSweep:
                var version = new WorkflowVersionRetentionService(
                    scopeFactory,
                    Options.Create(new WorkflowRetentionOptions()),
                    TimeProvider.System,
                    locks is null ? new SingleReplicaLeaderGate() : new ClusterWorkflowLeaderGate(locks),
                    NullLogger<WorkflowVersionRetentionService>.Instance);
                return new Subject(
                    WorkflowVersionRetentionService.LeaderLockKey,
                    async ct => await version.CleanupUnderLeaderAsync(ct), async ct => await version.RunCleanupTickAsync(ct));
            default:
                var history = new WorkflowExecutionHistoryRetentionService(
                    scopeFactory,
                    Options.Create(new WorkflowRetentionOptions()),
                    TimeProvider.System,
                    locks is null ? new SingleReplicaLeaderGate() : new ClusterWorkflowLeaderGate(locks),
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
    [InlineData(HistorySweep)]
    public async Task Non_leader_does_not_open_a_scope(string service)
    {
        var locks = Substitute.For<ISessionLocks>();
        locks.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IAsyncDisposable?>(null));
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var subject = Build(service, scopeFactory, locks);

        await subject.UnderLeader(CancellationToken.None);

        scopeFactory.DidNotReceive().CreateScope();
        await locks.Received(1).TryAcquireAsync(subject.LeaderLockKey, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Leader_opens_a_scope_and_releases_the_lock()
    {
        var held = Substitute.For<IAsyncDisposable>();
        var locks = Substitute.For<ISessionLocks>();
        locks.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IAsyncDisposable?>(held));
        var scopeFactory = ScopeFactoryReturningBareScope();
        var subject = Build(VersionSweep, scopeFactory, locks);

        await subject.UnderLeader(CancellationToken.None);

        scopeFactory.Received(1).CreateScope();
        await held.Received().DisposeAsync();
    }

    [Fact]
    public async Task Single_replica_without_locks_still_sweeps()
    {
        var scopeFactory = ScopeFactoryReturningBareScope();
        var subject = Build(VersionSweep, scopeFactory, locks: null);

        await subject.UnderLeader(CancellationToken.None);

        scopeFactory.Received(1).CreateScope();
    }

    [Theory]
    [InlineData(VersionSweep)]
    [InlineData(HistorySweep)]
    public async Task Retention_tick_does_not_propagate_a_transient_lock_acquisition_fault(string service)
    {
        var locks = Substitute.For<ISessionLocks>();
        locks.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<IAsyncDisposable?>(
                new InvalidOperationException("transient DB fault (stand-in for Npgsql 57P01)")));
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var subject = Build(service, scopeFactory, locks);

        var tick = async () => await subject.Tick(CancellationToken.None);

        await tick.Should().NotThrowAsync("a retention tick must never crash the host on a transient DB fault");
        scopeFactory.DidNotReceive().CreateScope();
    }
}
