using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Bootstrap;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Tests.Cluster.Mutex;
using Reeve.Infrastructure.Workloads;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads;

public sealed class WorkloadLeaderElectionTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Granted_requests_the_engine_key_and_leads()
    {
        var provider = new ScriptedMutexProvider();
        provider.Answer(new ScriptedMutex("workloads-engine"));

        var leadership = await ElectionOver(provider).TryAcquireAsync(CancellationToken.None).WaitAsync(Bound);

        leadership.Should().NotBeNull();
        provider.Asked.Should().ContainSingle().Which.Key.Should().Be("workloads-engine");
    }

    [Fact]
    public async Task Taken_answers_null()
    {
        var election = ElectionOver(new ScriptedMutexProvider());

        (await election.TryAcquireAsync(CancellationToken.None).WaitAsync(Bound)).Should().BeNull();
    }

    [Fact]
    public async Task The_callers_token_reaches_the_provider()
    {
        var provider = new ScriptedMutexProvider();
        using var shutdown = new CancellationTokenSource();

        await ElectionOver(provider).TryAcquireAsync(shutdown.Token).WaitAsync(Bound);

        provider.Asked.Should().ContainSingle().Which.Token.Should().Be(shutdown.Token);
    }

    [Fact]
    public async Task An_acquire_failure_reaches_the_runner()
    {
        var provider = new ScriptedMutexProvider { Failure = new InvalidOperationException("database is down") };
        var election = ElectionOver(provider);

        var act = () => election.TryAcquireAsync(CancellationToken.None).WaitAsync(Bound);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("database is down");
    }

    [Fact]
    public async Task Lost_is_the_mutexs_and_fires_with_it()
    {
        var mutex = new ScriptedMutex("workloads-engine");
        var provider = new ScriptedMutexProvider();
        provider.Answer(mutex);
        var leadership = (await ElectionOver(provider).TryAcquireAsync(CancellationToken.None).WaitAsync(Bound))!;

        leadership.Lost.IsCancellationRequested.Should().BeFalse("the mutex is held");
        mutex.Lose();

        leadership.Lost.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task Lost_stays_readable_and_cancelled_after_the_mutex_disposed_its_source()
    {
        var mutex = new ScriptedMutex("workloads-engine");
        var provider = new ScriptedMutexProvider();
        provider.Answer(mutex);
        var leadership = (await ElectionOver(provider).TryAcquireAsync(CancellationToken.None).WaitAsync(Bound))!;

        await leadership.DisposeAsync().AsTask().WaitAsync(Bound);

        mutex.Disposals.Should().Be(1);
        var lost = () => leadership.Lost;
        lost.Should().NotThrow("a caller may hold a leadership it has already resigned");
        leadership.Lost.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task Lost_still_reads_cancelled_after_the_resign_of_a_real_mutex()
    {
        await using var rig = new MutexRig();
        var leadership = (await ElectionOver(rig.Provider).TryAcquireAsync(CancellationToken.None).WaitAsync(Bound))!;
        var lost = leadership.Lost;

        await leadership.DisposeAsync().AsTask().WaitAsync(Bound);

        lost.IsCancellationRequested.Should().BeTrue();
        leadership.Lost.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task Not_serving_answers_null()
    {
        await using var rig = new MutexRig(phase: ReplicaPhase.Fenced);

        var leadership = await ElectionOver(rig.Provider).TryAcquireAsync(CancellationToken.None).WaitAsync(Bound);

        leadership.Should().BeNull();
        rig.Slots.Acquires.Should().BeEmpty("a replica that does not serve asks the database for nothing");
    }

    [Fact]
    public async Task A_held_key_is_refused_on_the_same_replica()
    {
        await using var rig = new MutexRig();
        var election = ElectionOver(rig.Provider);
        var first = await election.TryAcquireAsync(CancellationToken.None).WaitAsync(Bound);

        var second = await election.TryAcquireAsync(CancellationToken.None).WaitAsync(Bound);

        first.Should().NotBeNull();
        second.Should().BeNull("one engine leads, whichever replica asks");
        await first!.DisposeAsync();
    }

    [Fact]
    public async Task Dispose_releases_and_the_key_is_free_at_once()
    {
        await using var rig = new MutexRig();
        var election = ElectionOver(rig.Provider);
        var leadership = (await election.TryAcquireAsync(CancellationToken.None).WaitAsync(Bound))!;

        await leadership.DisposeAsync().AsTask().WaitAsync(Bound);

        rig.Slots.Releases.Should().ContainSingle();
        rig.Slots.ValidRows("workloads-engine").Should().Be(0);
        var again = await election.TryAcquireAsync(CancellationToken.None).WaitAsync(Bound);
        again.Should().NotBeNull("the release was awaited");
        await again!.DisposeAsync();
    }

    [Fact]
    public async Task Disposing_twice_releases_once()
    {
        await using var rig = new MutexRig();
        var leadership = (await ElectionOver(rig.Provider).TryAcquireAsync(CancellationToken.None).WaitAsync(Bound))!;

        await leadership.DisposeAsync().AsTask().WaitAsync(Bound);
        await leadership.DisposeAsync().AsTask().WaitAsync(Bound);

        rig.Slots.Releases.Should().ContainSingle();
    }

    [Fact]
    public async Task A_failed_release_does_not_throw()
    {
        await using var rig = new MutexRig();
        rig.Slots.ReleaseScript = _ => throw new InvalidOperationException("connection closed");
        var leadership = (await ElectionOver(rig.Provider).TryAcquireAsync(CancellationToken.None).WaitAsync(Bound))!;

        var resign = () => leadership.DisposeAsync().AsTask().WaitAsync(Bound);

        await resign.Should().NotThrowAsync("a throwing resign is a Critical pass for the runner, and the slot ends at its time to live");
    }

    [Fact]
    public async Task Drain_start_fires_lost_but_the_key_stays_held_until_the_resign()
    {
        await using var rig = new MutexRig();
        var election = ElectionOver(rig.Provider);
        var leadership = (await election.TryAcquireAsync(CancellationToken.None).WaitAsync(Bound))!;

        rig.Phase.Set(ReplicaPhase.Draining);
        await LostAsync(leadership.Lost);

        rig.Slots.Releases.Should().BeEmpty("the engine stops its units before it resigns");
        rig.Slots.ValidRows("workloads-engine").Should().Be(1);

        await leadership.DisposeAsync().AsTask().WaitAsync(Bound);
        rig.Slots.ValidRows("workloads-engine").Should().Be(0, "only now can a peer lead");
    }

    [Theory]
    [InlineData(ReplicaPhase.Fencing)]
    [InlineData(ReplicaPhase.Fenced)]
    public async Task A_fence_fires_lost(ReplicaPhase phase)
    {
        await using var rig = new MutexRig();
        var leadership = (await ElectionOver(rig.Provider).TryAcquireAsync(CancellationToken.None).WaitAsync(Bound))!;

        rig.Phase.Set(phase);

        await LostAsync(leadership.Lost);
        await leadership.DisposeAsync().AsTask().WaitAsync(Bound);
    }

    [Fact]
    public async Task Readmission_keeps_the_old_lost_fired_and_elects_again()
    {
        await using var rig = new MutexRig();
        var election = ElectionOver(rig.Provider);
        var old = (await election.TryAcquireAsync(CancellationToken.None).WaitAsync(Bound))!;
        rig.Phase.Set(ReplicaPhase.Fenced);
        await LostAsync(old.Lost);
        await old.DisposeAsync().AsTask().WaitAsync(Bound);

        rig.Phase.Set(ReplicaPhase.Serving);
        var renewed = await election.TryAcquireAsync(CancellationToken.None).WaitAsync(Bound);

        renewed.Should().NotBeNull("the engine elects again once the replica serves");
        renewed.Should().NotBeSameAs(old);
        renewed!.Lost.IsCancellationRequested.Should().BeFalse();
        old.Lost.IsCancellationRequested.Should().BeTrue("the old leadership never comes back");
        await renewed.DisposeAsync();
    }

    [Fact]
    public async Task A_dispose_and_retry_elects_again_on_this_replica()
    {
        await using var rig = new MutexRig();
        var election = ElectionOver(rig.Provider);

        var failed = (await election.TryAcquireAsync(CancellationToken.None).WaitAsync(Bound))!;
        await failed.DisposeAsync().AsTask().WaitAsync(Bound);
        var retry = await election.TryAcquireAsync(CancellationToken.None).WaitAsync(Bound);

        retry.Should().NotBeNull("the release lets any replica lead, this one included");
        retry!.Lost.IsCancellationRequested.Should().BeFalse();
        failed.Lost.IsCancellationRequested.Should().BeTrue();
        rig.Slots.Acquires.Select(call => call.Id).Distinct().Should().HaveCount(2, "a new acquire is a new slot");
        await retry.DisposeAsync();
    }

    private static WorkloadLeaderElection ElectionOver(IClusterMutexProvider provider) => new(provider, new SafeModeState(false, null));

    [Fact]
    public async Task Safe_mode_answers_null_and_asks_the_provider_for_nothing()
    {
        var provider = new ScriptedMutexProvider();
        provider.Answer(new ScriptedMutex("workloads-engine"));
        var election = new WorkloadLeaderElection(provider, new SafeModeState(true, "operator"));

        var leadership = await election.TryAcquireAsync(CancellationToken.None).WaitAsync(Bound);

        leadership.Should().BeNull("a safe-mode replica loads no plugins and must not lead the engine");
        provider.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task Leadership_follows_the_state_the_election_reads_at_each_call()
    {
        var state = Substitute.For<ISafeModeState>();
        state.IsActive.Returns(true);
        var provider = new ScriptedMutexProvider();
        provider.Answer(new ScriptedMutex("workloads-engine"));
        var election = new WorkloadLeaderElection(provider, state);
        (await election.TryAcquireAsync(CancellationToken.None).WaitAsync(Bound)).Should().BeNull();

        state.IsActive.Returns(false);
        var leadership = await election.TryAcquireAsync(CancellationToken.None).WaitAsync(Bound);

        leadership.Should().NotBeNull();
        provider.Asked.Should().ContainSingle().Which.Key.Should().Be("workloads-engine");
    }

    private static async Task LostAsync(CancellationToken lost)
    {
        var fired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = lost.UnsafeRegister(_ => fired.TrySetResult(), null);
        await fired.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);
    }
}
