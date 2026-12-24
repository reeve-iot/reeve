using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Automations.Seams;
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

    private static Subject Build(string service, IServiceScopeFactory scopeFactory, IClusterMutexProvider? mutexes)
    {
        switch (service)
        {
            case VersionSweep:
                var version = new WorkflowVersionRetentionService(
                    scopeFactory,
                    Options.Create(new WorkflowRetentionOptions()),
                    TimeProvider.System,
                    mutexes is null ? new SingleReplicaLeaderGate() : new ClusterWorkflowLeaderGate(mutexes),
                    NullLogger<WorkflowVersionRetentionService>.Instance);
                return new Subject(
                    WorkflowVersionRetentionService.LeaderLockKey,
                    async ct => await version.CleanupUnderLeaderAsync(ct), async ct => await version.RunCleanupTickAsync(ct));
            default:
                var history = new WorkflowExecutionHistoryRetentionService(
                    scopeFactory,
                    Options.Create(new WorkflowRetentionOptions()),
                    TimeProvider.System,
                    mutexes is null ? new SingleReplicaLeaderGate() : new ClusterWorkflowLeaderGate(mutexes),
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
        var mutexes = Substitute.For<IClusterMutexProvider>();
        mutexes.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IClusterMutex?>(null));
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var subject = Build(service, scopeFactory, mutexes);

        await subject.UnderLeader(CancellationToken.None);

        scopeFactory.DidNotReceive().CreateScope();
        await mutexes.Received(1).TryAcquireAsync(subject.LeaderLockKey, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Leader_opens_a_scope_and_releases_the_mutex()
    {
        var mutex = Substitute.For<IClusterMutex>();
        var mutexes = Substitute.For<IClusterMutexProvider>();
        mutexes.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IClusterMutex?>(mutex));
        var scopeFactory = ScopeFactoryReturningBareScope();
        var subject = Build(VersionSweep, scopeFactory, mutexes);

        await subject.UnderLeader(CancellationToken.None);

        scopeFactory.Received(1).CreateScope();
        await mutex.Received().DisposeAsync();
    }

    [Fact]
    public async Task Single_replica_without_a_mutex_provider_still_sweeps()
    {
        var scopeFactory = ScopeFactoryReturningBareScope();
        var subject = Build(VersionSweep, scopeFactory, mutexes: null);

        await subject.UnderLeader(CancellationToken.None);

        scopeFactory.Received(1).CreateScope();
    }

    [Theory]
    [InlineData(VersionSweep)]
    [InlineData(HistorySweep)]
    public async Task Retention_tick_does_not_propagate_a_transient_mutex_acquisition_fault(string service)
    {
        var mutexes = Substitute.For<IClusterMutexProvider>();
        mutexes.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<IClusterMutex?>(
                new InvalidOperationException("transient DB fault (stand-in for Npgsql 57P01)")));
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var subject = Build(service, scopeFactory, mutexes);

        var tick = async () => await subject.Tick(CancellationToken.None);

        await tick.Should().NotThrowAsync("a retention tick must never crash the host on a transient DB fault");
        scopeFactory.DidNotReceive().CreateScope();
    }
}
