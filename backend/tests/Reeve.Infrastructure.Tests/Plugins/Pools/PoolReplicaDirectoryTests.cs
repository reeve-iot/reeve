using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class PoolReplicaDirectoryTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly FakeTimeProvider clock = new(new DateTimeOffset(2026, 3, 1, 8, 0, 0, TimeSpan.Zero));
    private readonly PoolReplicaDirectory directory;

    public PoolReplicaDirectoryTests() => directory = new(NullLogger<PoolReplicaDirectory>.Instance, clock);

    [Fact]
    public void A_replica_published_for_one_pool_is_not_answered_for_another()
    {
        var replica = NewReplica("alpha");

        using var publication = directory.Publish(replica, _ => { }, CancellationToken.None);

        directory.TryGetLocal("alpha").Should().BeSameAs(replica);
        directory.TryGetLocal("beta").Should().BeNull();
    }

    [Fact]
    public void Two_pools_published_at_once_are_each_found_and_both_are_listed()
    {
        var alpha = NewReplica("alpha");
        var beta = NewReplica("beta");

        using var first = directory.Publish(alpha, _ => { }, CancellationToken.None);
        using var second = directory.Publish(beta, _ => { }, CancellationToken.None);

        directory.TryGetLocal("alpha").Should().BeSameAs(alpha);
        directory.TryGetLocal("beta").Should().BeSameAs(beta);
        directory.Find(alpha.ReplicaId).Should().BeSameAs(alpha);
        directory.Find(beta.ReplicaId).Should().BeSameAs(beta);
        directory.Find(PoolReplicaId.New()).Should().BeNull();
        directory.Published.Should().BeEquivalentTo([alpha, beta]);
    }

    [Fact]
    public async Task The_live_publications_carry_their_publish_time_and_a_pool_whose_session_ended_is_not_among_them()
    {
        var alpha = NewReplica("alpha");
        var beta = NewReplica("beta");
        using var ended = new CancellationTokenSource();
        using var first = directory.Publish(alpha, _ => { }, ended.Token);
        var alphaSince = clock.GetUtcNow();
        clock.Advance(TimeSpan.FromMinutes(2));
        using var second = directory.Publish(beta, _ => { }, CancellationToken.None);

        directory.Live().Should().BeEquivalentTo([new PoolPresence(alpha, alphaSince, true), new PoolPresence(beta, clock.GetUtcNow(), true)]);

        await ended.CancelAsync();

        directory.Live().Should().ContainSingle().Which.Replica.Should().BeSameAs(beta);
    }

    [Fact]
    public async Task A_waiter_for_a_pool_completes_at_that_pools_publish_and_not_at_another()
    {
        var waitingForBeta = directory.WaitForLocalAsync("beta", CancellationToken.None);
        var alpha = NewReplica("alpha");
        var beta = NewReplica("beta");

        using var other = directory.Publish(alpha, _ => { }, CancellationToken.None);

        waitingForBeta.IsCompleted.Should().BeFalse("a publication of another pool does not complete it");
        using var own = directory.Publish(beta, _ => { }, CancellationToken.None);
        (await waitingForBeta.WaitAsync(HangGuard)).Should().BeSameAs(beta);
    }

    [Fact]
    public async Task Cancelling_one_waiter_leaves_the_others_waiting()
    {
        using var cancellation = new CancellationTokenSource();
        var cancelled = directory.WaitForLocalAsync("alpha", cancellation.Token);
        var waiting = directory.WaitForLocalAsync("alpha", CancellationToken.None);

        await cancellation.CancelAsync();

        await cancelled.Invoking(task => task.WaitAsync(HangGuard)).Should().ThrowAsync<OperationCanceledException>();
        waiting.IsCompleted.Should().BeFalse();
        var replica = NewReplica("alpha");
        using var publication = directory.Publish(replica, _ => { }, CancellationToken.None);
        (await waiting.WaitAsync(HangGuard)).Should().BeSameAs(replica);
    }

    [Fact]
    public void A_second_publish_for_a_published_pool_is_refused()
    {
        using var first = directory.Publish(NewReplica("alpha"), _ => { }, CancellationToken.None);

        var second = () => directory.Publish(NewReplica("alpha"), _ => { }, CancellationToken.None);

        second.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void A_pool_can_publish_again_once_its_publication_is_disposed()
    {
        directory.Publish(NewReplica("alpha"), _ => { }, CancellationToken.None).Dispose();
        var next = NewReplica("alpha");

        using var publication = directory.Publish(next, _ => { }, CancellationToken.None);

        directory.TryGetLocal("alpha").Should().BeSameAs(next);
    }

    [Fact]
    public async Task A_replica_whose_session_ended_is_not_answered_though_not_yet_unpublished()
    {
        using var ended = new CancellationTokenSource();
        var replica = NewReplica("alpha");
        using var publication = directory.Publish(replica, _ => { }, ended.Token);

        await ended.CancelAsync();

        directory.TryGetLocal("alpha").Should().BeNull();
        directory.Find(replica.ReplicaId).Should().BeNull();
        directory.Published.Should().BeEmpty();
        directory.WaitForLocalAsync("alpha", CancellationToken.None).IsCompleted.Should().BeFalse();
    }

    [Fact]
    public void Abandoning_calls_the_callback_once_and_unpublishes()
    {
        var reasons = new List<string>();
        var replica = NewReplica("alpha");
        using var publication = directory.Publish(replica, reasons.Add, CancellationToken.None);

        directory.Abandon(replica.ReplicaId, "the lease check failed");
        directory.Abandon(replica.ReplicaId, "again");

        reasons.Should().Equal("the lease check failed");
        directory.TryGetLocal("alpha").Should().BeNull();
        directory.Find(replica.ReplicaId).Should().BeNull();
    }

    [Fact]
    public void Abandoning_an_unknown_replica_does_nothing()
    {
        var reasons = new List<string>();
        var replica = NewReplica("alpha");
        using var publication = directory.Publish(replica, reasons.Add, CancellationToken.None);

        directory.Abandon(PoolReplicaId.New(), "not this one");

        reasons.Should().BeEmpty();
        directory.TryGetLocal("alpha").Should().BeSameAs(replica);
    }

    [Fact]
    public void Abandoning_after_the_publication_was_disposed_does_nothing()
    {
        var reasons = new List<string>();
        var replica = NewReplica("alpha");
        directory.Publish(replica, reasons.Add, CancellationToken.None).Dispose();

        directory.Abandon(replica.ReplicaId, "too late");

        reasons.Should().BeEmpty();
    }

    [Fact]
    public void The_callback_runs_outside_the_lock()
    {
        var replica = NewReplica("alpha");
        var answeredFromAnotherThread = false;
        using var publication = directory.Publish(replica, _ =>
            answeredFromAnotherThread = Task.Run(() => directory.TryGetLocal("alpha")).Wait(HangGuard), CancellationToken.None);

        directory.Abandon(replica.ReplicaId, "reason");

        answeredFromAnotherThread.Should().BeTrue("another thread can use the directory while the callback runs");
    }

    [Fact]
    public void Disposing_a_publication_does_not_unpublish_a_later_replica_of_the_pool()
    {
        using var ended = new CancellationTokenSource();
        var old = directory.Publish(NewReplica("alpha"), _ => { }, ended.Token);
        ended.Cancel();
        var next = NewReplica("alpha");
        using var current = directory.Publish(next, _ => { }, CancellationToken.None);

        old.Dispose();

        directory.TryGetLocal("alpha").Should().BeSameAs(next);
    }

    [Fact]
    public void An_observer_registered_before_a_publish_and_one_registered_after_it_both_see_the_replica_once()
    {
        var before = new List<PoolReplica>();
        var after = new List<PoolReplica>();
        var replica = NewReplica("alpha");
        using var early = directory.Observe(before.Add);

        using var publication = directory.Publish(replica, _ => { }, CancellationToken.None);
        using var late = directory.Observe(after.Add);

        before.Should().Equal(replica);
        after.Should().Equal(replica);
    }

    [Fact]
    public void A_throwing_observer_does_not_keep_the_next_from_being_called_and_is_logged()
    {
        var recording = new RecordingLoggerProvider();
        var logged = NewDirectory(recording);
        var seen = new List<PoolReplica>();
        var replica = NewReplica("alpha");
        using var throwing = logged.Observe(_ => throw new InvalidOperationException("observer failed"));
        using var next = logged.Observe(seen.Add);

        using var publication = logged.Publish(replica, _ => { }, CancellationToken.None);

        seen.Should().Equal(replica);
        recording.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Error && entry.Message.Contains("alpha"));
    }

    [Fact]
    public void A_throwing_observer_is_still_called_for_each_replica_published_at_registration_and_each_failure_is_logged()
    {
        var recording = new RecordingLoggerProvider();
        var logged = NewDirectory(recording);
        using var first = logged.Publish(NewReplica("alpha"), _ => { }, CancellationToken.None);
        using var second = logged.Publish(NewReplica("beta"), _ => { }, CancellationToken.None);
        var called = new List<string>();

        var register = () => logged.Observe(replica =>
        {
            called.Add(replica.PoolId);
            throw new InvalidOperationException("observer failed");
        }).Dispose();

        register.Should().NotThrow();
        called.Should().BeEquivalentTo(["alpha", "beta"]);
        recording.Entries.Where(entry => entry.Level == LogLevel.Error).Should().HaveCount(2);
    }

    [Fact]
    public void A_disposed_observer_is_not_called_again()
    {
        var seen = new List<PoolReplica>();
        directory.Observe(seen.Add).Dispose();

        using var publication = directory.Publish(NewReplica("alpha"), _ => { }, CancellationToken.None);

        seen.Should().BeEmpty();
    }

    [Fact]
    public async Task A_wait_after_retire_is_cancelled_and_a_waiting_one_is_cancelled_by_it()
    {
        var waiting = directory.WaitForLocalAsync("alpha", CancellationToken.None);

        directory.Retire("alpha");

        await waiting.Invoking(task => task.WaitAsync(HangGuard)).Should().ThrowAsync<OperationCanceledException>();
        await directory.WaitForLocalAsync("alpha", CancellationToken.None).Invoking(task => task.WaitAsync(HangGuard)).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_retired_pool_still_answers_a_replica_that_is_published()
    {
        var replica = NewReplica("alpha");
        using var publication = directory.Publish(replica, _ => { }, CancellationToken.None);

        directory.Retire("alpha");

        (await directory.WaitForLocalAsync("alpha", CancellationToken.None).WaitAsync(HangGuard)).Should().BeSameAs(replica);
    }

    [Fact]
    public async Task Publish_against_a_concurrent_wait_for_the_same_pool_gives_the_waiter_that_replica()
    {
        var replica = NewReplica("alpha");
        using var start = new Barrier(2);

        var waiter = Task.Run(() =>
        {
            start.SignalAndWait(HangGuard);
            return directory.WaitForLocalAsync("alpha", CancellationToken.None);
        });
        var publisher = Task.Run(() =>
        {
            start.SignalAndWait(HangGuard);
            return directory.Publish(replica, _ => { }, CancellationToken.None);
        });

        using var publication = await publisher.WaitAsync(HangGuard);
        var answered = await waiter.WaitAsync(HangGuard);
        answered.Should().BeSameAs(replica);
    }

    [Fact]
    public async Task Two_abandons_against_the_disposal_of_the_publication_never_run_the_callback_after_the_disposal_returned()
    {
        const int Rounds = 200;
        for (var round = 0; round < Rounds; round++)
        {
            var calls = 0;
            var countWhenDisposed = -1;
            var racing = new PoolReplicaDirectory(NullLogger<PoolReplicaDirectory>.Instance, TimeProvider.System);
            var replica = NewReplica("alpha");
            var publication = racing.Publish(replica, _ => Interlocked.Increment(ref calls), CancellationToken.None);
            using var start = new Barrier(3);

            var abandoning = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
            {
                start.SignalAndWait(HangGuard);
                racing.Abandon(replica.ReplicaId, "reason");
            })).ToArray();
            var disposing = Task.Run(() =>
            {
                start.SignalAndWait(HangGuard);
                publication.Dispose();
                Volatile.Write(ref countWhenDisposed, Volatile.Read(ref calls));
            });

            await Task.WhenAll([.. abandoning, disposing]).WaitAsync(HangGuard);
            Volatile.Read(ref calls).Should().BeLessThanOrEqualTo(1);
            Volatile.Read(ref calls).Should().Be(Volatile.Read(ref countWhenDisposed), "the callback does not run after the disposal returned");
            racing.TryGetLocal("alpha").Should().BeNull();
        }
    }

    [Fact]
    public async Task Observe_against_a_concurrent_publish_sees_the_replica_exactly_once()
    {
        var replica = NewReplica("alpha");
        var seen = new List<PoolReplica>();
        var gate = new Lock();
        using var start = new Barrier(2);
        IDisposable? registration = null;
        PoolPublication? publication = null;

        var observing = Task.Run(() =>
        {
            start.SignalAndWait(HangGuard);
            registration = directory.Observe(found =>
            {
                lock (gate)
                {
                    seen.Add(found);
                }
            });
        });
        var publishing = Task.Run(() =>
        {
            start.SignalAndWait(HangGuard);
            publication = directory.Publish(replica, _ => { }, CancellationToken.None);
        });

        await Task.WhenAll(observing, publishing).WaitAsync(HangGuard);
        registration!.Dispose();
        publication!.Dispose();
        lock (gate)
        {
            seen.Should().Equal(replica);
        }
    }

    [Fact]
    public void Presence_of_a_published_pool_is_its_replica_and_the_publish_time()
    {
        var replica = NewReplica("alpha");
        clock.Advance(TimeSpan.FromMinutes(3));
        var publishedAt = clock.GetUtcNow();

        using var publication = directory.Publish(replica, _ => { }, CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(1));

        directory.Of("alpha").Should().Be(new PoolPresence(replica, publishedAt, true));
    }

    [Fact]
    public void Presence_after_the_session_ended_is_the_time_it_ended()
    {
        var replica = NewReplica("alpha");
        var publication = directory.Publish(replica, _ => { }, CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(2));
        var endedAt = clock.GetUtcNow();
        publication.Dispose();
        clock.Advance(TimeSpan.FromMinutes(5));

        directory.Of("alpha").Should().Be(new PoolPresence(null, endedAt, true));
    }

    [Fact]
    public void Presence_between_the_end_of_the_session_and_the_dispose_of_its_publication_is_no_replica_and_the_present_time()
    {
        using var ended = new CancellationTokenSource();
        using var publication = directory.Publish(NewReplica("alpha"), _ => { }, ended.Token);
        clock.Advance(TimeSpan.FromMinutes(2));
        ended.Cancel();
        clock.Advance(TimeSpan.FromSeconds(4));

        directory.Of("alpha").Should().Be(new PoolPresence(null, clock.GetUtcNow(), true));
    }

    [Fact]
    public void Presence_of_a_pool_never_published_is_the_directory_s_start_and_not_ever_published()
    {
        var started = clock.GetUtcNow();
        clock.Advance(TimeSpan.FromMinutes(9));

        directory.Of("alpha").Should().Be(new PoolPresence(null, started, false));
    }

    private static PoolReplicaDirectory NewDirectory(RecordingLoggerProvider recording) =>
        new(LoggerFactory.Create(builder => builder.AddProvider(recording)).CreateLogger<PoolReplicaDirectory>(), TimeProvider.System);

    private static PoolReplica NewReplica(string poolId) =>
        new(poolId, PoolReplicaId.New(), Environment.ProcessId, Substitute.For<IPoolCaller>(), CancellationToken.None);
}
