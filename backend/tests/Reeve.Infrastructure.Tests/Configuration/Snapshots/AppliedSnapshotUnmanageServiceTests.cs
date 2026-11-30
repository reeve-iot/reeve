using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Bootstrap;
using Reeve.Cluster;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Configuration.Snapshots;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Tests.Configuration.Snapshots;

public sealed class AppliedSnapshotUnmanageServiceTests
{
    private readonly IAppliedSnapshotUnmanage unmanage = Substitute.For<IAppliedSnapshotUnmanage>();

    private readonly AppliedSnapshotUnmanageProgress progress = new();

    private readonly IManagedConfigurationReporter reporter = Substitute.For<IManagedConfigurationReporter>();

    private AppliedSnapshotUnmanageService Service(IReplicaPhase? phase = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(unmanage);
        services.AddSingleton(Substitute.For<IChangeLog>());
        services.AddScoped(_ => new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options));
        var identity = Substitute.For<IRecoveryReplicaIdentity>();
        identity.ReplicaId.Returns("r1");
        return new AppliedSnapshotUnmanageService(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), identity, phase ?? Joined(), progress, new AppliedSnapshotIssues(reporter), NullLogger<AppliedSnapshotUnmanageService>.Instance);
    }

    private static IReplicaPhase Joined(ReplicaPhase phase = ReplicaPhase.Loading)
    {
        var joined = Substitute.For<IReplicaPhase>();
        joined.Current.Returns(phase);
        return joined;
    }

    [Fact]
    public async Task A_release_before_the_replica_has_joined_waits_for_the_join()
    {
        var change = new TaskCompletionSource<ReplicaPhase>(TaskCreationOptions.RunContinuationsAsynchronously);
        var phase = Substitute.For<IReplicaPhase>();
        phase.Current.Returns(ReplicaPhase.Starting);
        phase.WaitForChangeAsync(ReplicaPhase.Starting, Arg.Any<CancellationToken>()).Returns(change.Task);
        unmanage.RunAsync(default!, default!, default!, default).ReturnsForAnyArgs(Task.FromResult(1));

        var start = Service(phase).StartAsync(CancellationToken.None);

        start.IsCompleted.Should().BeFalse("the replica has no member row yet");
        progress.Ended.IsCompleted.Should().BeFalse();
        await unmanage.DidNotReceiveWithAnyArgs().RunAsync(default!, default!, default!, default);
        change.SetResult(ReplicaPhase.Loading);
        await start;
        await unmanage.Received(1).RunAsync(Arg.Any<ReeveDbContext>(), Arg.Any<IChangeLog>(), "r1", Arg.Any<CancellationToken>());
        progress.Ended.IsCompletedSuccessfully.Should().BeTrue();
    }

    [Fact]
    public async Task A_host_that_never_joins_never_releases_and_its_start_can_be_cancelled()
    {
        var phase = Substitute.For<IReplicaPhase>();
        phase.Current.Returns(ReplicaPhase.Starting);
        phase.WaitForChangeAsync(ReplicaPhase.Starting, Arg.Any<CancellationToken>()).Returns(call =>
        {
            var never = new TaskCompletionSource<ReplicaPhase>(TaskCreationOptions.RunContinuationsAsynchronously);
            call.ArgAt<CancellationToken>(1).Register(() => never.TrySetCanceled());
            return never.Task;
        });
        using var cancelled = new CancellationTokenSource();

        var start = Service(phase).StartAsync(cancelled.Token);
        await cancelled.CancelAsync();

        await FluentActions.Awaiting(() => start).Should().ThrowAsync<OperationCanceledException>();
        await unmanage.DidNotReceiveWithAnyArgs().RunAsync(default!, default!, default!, default);
        progress.Ended.IsCompletedSuccessfully.Should().BeTrue();
    }

    [Fact]
    public async Task A_join_that_ends_in_an_exit_never_releases()
    {
        var phase = Substitute.For<IReplicaPhase>();
        phase.Current.Returns(ReplicaPhase.Starting);
        phase.WaitForChangeAsync(ReplicaPhase.Starting, Arg.Any<CancellationToken>()).Returns(Task.FromResult(ReplicaPhase.Exited));

        await Service(phase).StartAsync(CancellationToken.None);

        await unmanage.DidNotReceiveWithAnyArgs().RunAsync(default!, default!, default!, default);
    }

    [Fact]
    public async Task A_replica_that_has_already_exited_never_releases()
    {
        await Service(Joined(ReplicaPhase.Exited)).StartAsync(CancellationToken.None);

        await unmanage.DidNotReceiveWithAnyArgs().RunAsync(default!, default!, default!, default);
    }

    [Theory]
    [InlineData(ReplicaPhase.Loading)]
    [InlineData(ReplicaPhase.Serving)]
    public async Task A_single_host_that_has_its_own_member_row_releases_at_once(ReplicaPhase phase)
    {
        unmanage.RunAsync(default!, default!, default!, default).ReturnsForAnyArgs(Task.FromResult(1));

        await Service(Joined(phase)).StartAsync(CancellationToken.None);

        await unmanage.Received(1).RunAsync(Arg.Any<ReeveDbContext>(), Arg.Any<IChangeLog>(), "r1", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_replica_whose_snapshots_cannot_be_carried_back_still_starts()
    {
        unmanage.RunAsync(default!, default!, default!, default).ReturnsForAnyArgs(_ => Task.FromException<int>(new InvalidOperationException("The rows cannot be written.")));

        var start = () => Service().StartAsync(CancellationToken.None);

        await start.Should().NotThrowAsync();
        await unmanage.Received(1).RunAsync(Arg.Any<ReeveDbContext>(), Arg.Any<IChangeLog>(), "r1", Arg.Any<CancellationToken>());
        progress.Ended.IsCompletedSuccessfully.Should().BeTrue("the snapshot that stays active is read again once the step has ended");
    }

    [Fact]
    public async Task A_snapshot_that_could_not_be_released_is_reported_as_invalid_configuration_of_its_feature_naming_why()
    {
        var carryOver = new AppliedSnapshotCarryOverException("the secret source of Token did not answer, and carrying the snapshot over now would leave them not set");
        unmanage.RunAsync(default!, default!, default!, default).ReturnsForAnyArgs(_ => Task.FromException<int>(new AggregateException(
            new AppliedSnapshotReleaseException("workload-orchestrator", carryOver),
            new AppliedSnapshotReleaseException("workload-providers", new InvalidOperationException("db password=hunter2")))));

        await Service().StartAsync(CancellationToken.None);

        reporter.Received(1).Invalid("workload-orchestrator", Arg.Is<string>(reason =>
            reason.Contains("secret source of Token did not answer") && reason.Contains("Restart this replica to try again")));
        reporter.Received(1).Invalid("workload-providers", Arg.Is<string>(reason =>
            reason.Contains("InvalidOperationException") && !reason.Contains("hunter2")));
    }

    [Fact]
    public async Task A_failure_that_arrives_with_a_cancelled_start_is_not_swallowed()
    {
        using var cancelled = new CancellationTokenSource();
        unmanage.RunAsync(default!, default!, default!, default).ReturnsForAnyArgs(_ =>
        {
            cancelled.Cancel();
            return Task.FromException<int>(new InvalidOperationException("The rows cannot be written."));
        });

        var start = () => Service().StartAsync(cancelled.Token);

        await start.Should().ThrowAsync<InvalidOperationException>();
    }
}
