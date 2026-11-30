using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.OwnedUnits;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Integrations.MatterBridge;

public sealed class MatterBridgeLinkOwnedUnitTests
{
    private const string Kind = MatterBridgeLinkOwnedUnit.Key;

    [Fact]
    public async Task Acquire_after_bind_enters_the_link_and_marks_this_replica_owner()
    {
        var (unit, held) = NewUnit();
        var link = Bind(unit);
        unit.IsOwner.Should().BeFalse("binding alone does not enter: the tenure decides when to own");

        await unit.OnAcquiredAsync(new TestOwnedContext(Kind), CancellationToken.None);

        unit.IsOwner.Should().BeTrue();
        link.Entered.Should().Be(1);
        link.Exited.Should().Be(0);
        held.Snapshot().Should().Equal(Kind);
    }

    [Fact]
    public async Task Loss_exits_the_link_and_clears_ownership_and_the_held_kind()
    {
        var (unit, held) = NewUnit();
        var link = Bind(unit);
        var context = new TestOwnedContext(Kind);
        await unit.OnAcquiredAsync(context, CancellationToken.None);

        await unit.OnLostAsync(context);

        unit.IsOwner.Should().BeFalse();
        link.Entered.Should().Be(1);
        link.Exited.Should().Be(1, "a lost tenure tears the link down exactly once");
        held.Snapshot().Should().BeEmpty();
    }

    [Fact]
    public async Task A_loss_of_a_tenure_that_never_started_exits_nothing()
    {
        var (unit, held) = NewUnit();
        var link = Bind(unit);
        using var stopped = new CancellationTokenSource();
        await stopped.CancelAsync();
        var context = new TestOwnedContext(Kind);

        await unit.OnAcquiredAsync(context, stopped.Token);
        await unit.OnLostAsync(context);

        unit.IsOwner.Should().BeFalse();
        link.Entered.Should().Be(0, "the stop had begun before the acquire ran");
        link.Exited.Should().Be(0);
        held.Snapshot().Should().BeEmpty();
    }

    [Fact]
    public async Task A_new_tenure_after_a_loss_starts_a_fresh_link_under_the_new_guard()
    {
        var (unit, _) = NewUnit();
        var link = Bind(unit);
        var first = new TestOwnedContext(Kind);
        await unit.OnAcquiredAsync(first, CancellationToken.None);
        await unit.OnLostAsync(first);
        var second = new TestOwnedContext(Kind);

        await unit.OnAcquiredAsync(second, CancellationToken.None);

        link.Entered.Should().Be(2);
        link.Exited.Should().Be(1);
        unit.IsOwner.Should().BeTrue();
        unit.EnsureOwner();
        second.Checks.Should().Be(1, "the guard asks the tenure now held");
        first.Checks.Should().Be(0);
    }

    [Fact]
    public async Task Ownership_assigned_before_the_host_binds_enters_on_bind()
    {
        var (unit, _) = NewUnit();
        await unit.OnAcquiredAsync(new TestOwnedContext(Kind), CancellationToken.None);
        unit.IsOwner.Should().BeTrue();

        var link = Bind(unit);

        await unit.ReplayEnterTaskForTests!.WaitAsync(TimeSpan.FromSeconds(5));
        link.Entered.Should().Be(1, "a tenure that started before Bind enters the link on Bind");
    }

    [Fact]
    public async Task Bind_replay_racing_a_loss_does_not_enter_on_a_non_owner()
    {
        var (unit, _) = NewUnit();
        var context = new TestOwnedContext(Kind);
        await unit.OnAcquiredAsync(context, CancellationToken.None);
        unit.OnReplayBeforeEnterForTests = () => unit.OnLostAsync(context);

        var link = Bind(unit);

        await unit.ReplayEnterTaskForTests!.WaitAsync(TimeSpan.FromSeconds(5));
        link.Entered.Should().Be(0, "the replay must not enter after the tenure was lost");
        unit.IsOwner.Should().BeFalse();
    }

    [Fact]
    public async Task Ownership_ends_when_the_stop_begins_before_the_loss_handler_runs()
    {
        var (unit, held) = NewUnit();
        Bind(unit);
        using var stop = new CancellationTokenSource();
        await unit.OnAcquiredAsync(new TestOwnedContext(Kind), stop.Token);

        await stop.CancelAsync();

        unit.IsOwner.Should().BeFalse("the host must not re-enter the link once the stop has begun");
        held.Snapshot().Should().Equal(Kind);
    }

    [Fact]
    public async Task A_link_that_fails_to_enter_does_not_fail_the_acquire_and_the_kind_stays_held()
    {
        var (unit, held) = NewUnit();
        unit.Bind(_ => throw new InvalidOperationException("broker down"), _ => Task.CompletedTask);

        var acquire = () => unit.OnAcquiredAsync(new TestOwnedContext(Kind), CancellationToken.None);

        await acquire.Should().NotThrowAsync();
        unit.IsOwner.Should().BeTrue("the host's reconcile pass retries the entry while the tenure holds");
        held.Snapshot().Should().Equal(Kind);
    }

    [Fact]
    public async Task The_guard_passes_while_the_tenure_holds()
    {
        var (unit, _) = NewUnit();
        Bind(unit);
        var context = new TestOwnedContext(Kind);
        await unit.OnAcquiredAsync(context, CancellationToken.None);

        unit.EnsureOwner();

        context.Checks.Should().Be(1);
    }

    [Fact]
    public async Task The_guard_throws_when_the_tenure_refuses_the_check()
    {
        var (unit, _) = NewUnit();
        Bind(unit);
        var context = new TestOwnedContext(Kind);
        await unit.OnAcquiredAsync(context, CancellationToken.None);
        context.Revoke();

        var check = unit.EnsureOwner;

        check.Should().Throw<OwnershipLostException>();
    }

    [Fact]
    public void The_guard_throws_when_this_replica_holds_no_tenure()
    {
        var (unit, _) = NewUnit();
        Bind(unit);

        var check = unit.EnsureOwner;

        check.Should().Throw<OwnershipLostException>();
    }

    [Fact]
    public async Task The_guard_throws_for_as_long_as_the_exit_runs_past_the_library_waiting_for_it()
    {
        var (unit, _) = NewUnit();
        var exitStarted = new TaskCompletionSource();
        var releaseExit = new TaskCompletionSource();
        unit.Bind(_ => Task.CompletedTask, async _ =>
        {
            exitStarted.SetResult();
            await releaseExit.Task;
        });
        var context = new TestOwnedContext(Kind);
        using var stop = new CancellationTokenSource();
        await unit.OnAcquiredAsync(context, stop.Token);
        context.Revoke();
        await stop.CancelAsync();

        var loss = unit.OnLostAsync(context);
        await exitStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        loss.IsCompleted.Should().BeFalse("the exit is still running");
        Action check = unit.EnsureOwner;
        check.Should().Throw<OwnershipLostException>();
        unit.IsOwner.Should().BeFalse();

        releaseExit.SetResult();
        await loss;
        check.Should().Throw<OwnershipLostException>();
    }

    private static (MatterBridgeLinkOwnedUnit Unit, HeldUnitKinds Held) NewUnit()
    {
        var held = new HeldUnitKinds();
        return (new MatterBridgeLinkOwnedUnit(held, NullLogger<MatterBridgeLinkOwnedUnit>.Instance), held);
    }

    private static Link Bind(MatterBridgeLinkOwnedUnit unit)
    {
        var link = new Link();
        unit.Bind(
            _ => { Interlocked.Increment(ref link.entered); return Task.CompletedTask; },
            _ => { Interlocked.Increment(ref link.exited); return Task.CompletedTask; });
        return link;
    }

    private sealed class Link
    {
        public int entered;
        public int exited;

        public int Entered => Volatile.Read(ref entered);

        public int Exited => Volatile.Read(ref exited);
    }
}
