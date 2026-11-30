using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Cluster;
using Reeve.Infrastructure.Configuration.Snapshots;
using Reeve.Infrastructure.Tests.Cluster.Units;

namespace Reeve.Infrastructure.Tests.Configuration.Snapshots;

public sealed class AppliedSnapshotRetentionJobTests
{
    private readonly CountingTime time = new();
    private int scopes;

    private AppliedSnapshotRetentionJob Job(Action? beforeFailing = null)
    {
        var factory = Substitute.For<IServiceScopeFactory>();
        factory.CreateScope().Returns(_ =>
        {
            Interlocked.Increment(ref scopes);
            beforeFailing?.Invoke();
            throw new InvalidOperationException("The database is not reachable.");
        });
        return new AppliedSnapshotRetentionJob(factory, time, NullLogger<AppliedSnapshotRetentionJob>.Instance);
    }

    [Fact]
    public async Task A_lost_tenure_ends_a_pass_before_it_touches_the_database()
    {
        var context = new TestOwnedContext(AppliedSnapshotRetentionJob.Key);
        context.Revoke();

        var pass = () => Job().RunOnceAsync(context, CancellationToken.None);

        await pass.Should().ThrowAsync<OwnershipLostException>();
        scopes.Should().Be(0);
    }

    [Fact]
    public async Task A_pass_that_fails_is_logged_and_does_not_end_the_job()
    {
        var context = new TestOwnedContext(AppliedSnapshotRetentionJob.Key);

        var pass = () => Job().RunOnceAsync(context, CancellationToken.None);

        await pass.Should().NotThrowAsync();
        scopes.Should().Be(1);
    }

    [Fact]
    public async Task A_pass_that_fails_while_the_job_is_stopping_is_not_swallowed()
    {
        using var stopping = new CancellationTokenSource();
        var context = new TestOwnedContext(AppliedSnapshotRetentionJob.Key);

        var pass = () => Job(stopping.Cancel).RunOnceAsync(context, stopping.Token);

        await pass.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task While_owned_a_pass_runs_at_the_start_and_again_every_interval_and_stops_with_the_tenure()
    {
        var run = new OwnedJobRun<AppliedSnapshotRetentionJob>(Job(), time, AppliedSnapshotRetentionJob.Key);
        await CountingTime.UntilAsync(() => Volatile.Read(ref scopes) == 1 && time.Timers >= 1, "the first pass was expected within 30 seconds");

        time.Advance(AppliedSnapshotRetentionJob.Interval);
        await CountingTime.UntilAsync(() => Volatile.Read(ref scopes) == 2, "the second pass was expected within 30 seconds of the interval");
        await run.LoseAsync();
        time.Advance(AppliedSnapshotRetentionJob.Interval * 3);

        scopes.Should().Be(2, "no pass starts once the tenure ended");
    }
}
