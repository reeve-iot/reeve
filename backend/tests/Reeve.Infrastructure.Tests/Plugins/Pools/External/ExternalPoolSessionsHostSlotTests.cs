using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Tests.Cluster.Mutex;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.External;

public sealed partial class ExternalPoolSessionsTests
{
    private const string HostSlotLostReason = "this backend no longer holds the pool's host slot";

    private const int LongHeartbeatSeconds = 60;

    private static readonly TimeSpan RenewInterval = new ClusterMutexOptions().RenewInterval;

    private static string HostKey(string poolId) => PoolHostSlots.Key(poolId);

    private static string HostId(Guid replicaId) => PoolHostSlots.IdOf(TestHostSlots.Backend, replicaId);

    private static (TaskCompletionSource Entered, TaskCompletionSource<bool> Gate) HoldRelease(Rig rig)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Slots.ReleaseScript = async _ =>
        {
            entered.TrySetResult();
            return await gate.Task;
        };
        return (entered, gate);
    }

    private static async Task EndRefusalAsync(CancellationTokenSource aborted, Dial dial, Task<PoolHelloAck> hello)
    {
        await aborted.CancelAsync();
        try
        {
            await dial.Accept.WaitAsync(HangGuard);
        }
        catch (OperationCanceledException)
        {
        }

        await hello.Invoking(task => task.WaitAsync(HangGuard)).Should().ThrowAsync<PoolProtocolException>();
    }

    private static async Task TickAsync(Rig rig)
    {
        rig.Time.Advance(RenewInterval);
        await rig.Slots.NextRenewAsync();
    }

    private static int Entries(Rig rig, LogLevel level, string text) =>
        rig.Logs.Entries.Count(entry => entry.Level == level && entry.Message.Contains(text, StringComparison.Ordinal));

    [Fact]
    public async Task A_session_that_connects_takes_the_host_slot_of_its_pool_with_the_ttl_the_grace_the_renewal_and_the_margin_give()
    {
        await using var rig = new Rig();
        var minted = Guid.NewGuid();

        var dial = await rig.ConnectAsync("garage", replicaId: minted);

        dial.Ack.Accepted.Should().BeTrue();
        var acquire = rig.Slots.Acquires.Should().ContainSingle().Which;
        acquire.Key.Should().Be("plugin-pool-host:garage");
        acquire.Id.Should().Be(HostId(minted));
        acquire.Limit.Should().Be(1);
        var grace = new PluginPoolsOptions().SessionGrace();
        acquire.Ttl.Should().Be(grace + new ClusterMutexOptions().RenewInterval + new ClusterOptions().SafetyMargin);
        rig.Slots.Releases.Should().BeEmpty();
    }

    [Fact]
    public async Task A_second_backend_asking_for_the_same_process_during_the_first_backends_grace_is_refused_pool_hosted_elsewhere_until_the_first_released()
    {
        await using var first = new Rig(LongHeartbeatSeconds);
        await using var second = new Rig(LongHeartbeatSeconds, first.Slots, "backend-b");
        var process = Guid.NewGuid();
        var dial = await first.ConnectAsync("garage", replicaId: process);
        var replica = await first.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);
        var lost = Rig.WhenCancelled(replica.Lost);
        await dial.ClosePeerAsync();
        await dial.Accept.WaitAsync(HangGuard);
        await first.Time.WaitForTimerAsync(first.Sessions.Grace);

        var elsewhere = await second.ConnectAsync("garage", replicaId: process);
        await elsewhere.Accept.WaitAsync(HangGuard);

        elsewhere.Ack.Refusal.Should().Be(PoolRefusals.PoolHostedElsewhere);
        first.Slots.Acquires.Select(call => call.Id).Should().Equal(HostId(process), PoolHostSlots.IdOf("backend-b", process));
        first.Slots.Releases.Should().BeEmpty("the answer was Full, so the second backend granted nothing and released nothing, and the first still holds its slot");
        first.Time.Advance(first.Sessions.Grace);
        await lost.WaitAsync(HangGuard);
        await first.WhenHostSlotReleasedAsync("garage", replica);
        (await second.ConnectAsync("garage", replicaId: process)).Ack.Accepted.Should().BeTrue("the first backend released the slot");
    }

    [Fact]
    public async Task A_pool_whose_host_slot_another_backend_holds_is_refused_pool_hosted_elsewhere_and_nothing_is_released()
    {
        await using var rig = new Rig();
        (await rig.Slots.AcquireAsync(HostKey("garage"), "another-backend", 1, TimeSpan.FromMinutes(5))).Should().BeOfType<SlotAcquireResult.Acquired>();

        var refused = await rig.ConnectAsync("garage");
        await refused.Accept.WaitAsync(HangGuard);

        refused.Ack.Accepted.Should().BeFalse();
        refused.Ack.Refusal.Should().Be(PoolRefusals.PoolHostedElsewhere);
        rig.Slots.Releases.Should().BeEmpty("nothing was granted");
        rig.Directory.TryGetLocal("garage").Should().BeNull();
        Entries(rig, LogLevel.Warning, "Pool garage refused a session: pool_hosted_elsewhere.").Should().Be(1);
    }

    [Fact]
    public async Task A_backend_that_stops_serving_during_the_acquire_refuses_backend_not_serving_and_releases_nothing()
    {
        await using var rig = new Rig();
        rig.Slots.NextAcquire = new SlotAcquireResult.NotServing();

        var refused = await rig.ConnectAsync("garage");
        await refused.Accept.WaitAsync(HangGuard);

        refused.Ack.Refusal.Should().Be(PoolRefusals.BackendNotServing);
        rig.Slots.Releases.Should().BeEmpty("nothing was granted");
        rig.Directory.TryGetLocal("garage").Should().BeNull();
    }

    [Fact]
    public async Task A_host_slot_answered_unknown_is_released_by_id_before_host_slot_unknown_is_sent()
    {
        await using var rig = new Rig();
        rig.Slots.NextAcquire = new SlotAcquireResult.Unknown();
        var release = HoldRelease(rig);
        var minted = Guid.NewGuid();
        var refusalWrite = new BlockedWriteStream();
        using var aborted = new CancellationTokenSource();
        var dial = rig.Open("garage", replicaId: minted, blockedWrite: refusalWrite, aborted: aborted.Token);

        var hello = dial.HelloAsync();
        await release.Entered.Task.WaitAsync(HangGuard);

        refusalWrite.WriteEntered.IsCompleted.Should().BeFalse("the host writes its refusal only after the release, which the test holds open");
        rig.Slots.Releases.Should().ContainSingle().Which.Should().Be(new ReleaseCall(HostKey("garage"), HostId(minted), null));
        release.Gate.SetResult(true);
        await refusalWrite.WriteEntered.WaitAsync(HangGuard);
        rig.Directory.TryGetLocal("garage").Should().BeNull();
        await EndRefusalAsync(aborted, dial, hello);
    }

    [Fact]
    public async Task A_host_slot_acquire_that_throws_is_released_by_id_before_host_slot_unknown_is_sent()
    {
        await using var rig = new Rig();
        rig.Slots.AcquireFailure = new InvalidOperationException("the database is down");
        var release = HoldRelease(rig);
        var minted = Guid.NewGuid();
        var refusalWrite = new BlockedWriteStream();
        using var aborted = new CancellationTokenSource();
        var dial = rig.Open("garage", replicaId: minted, blockedWrite: refusalWrite, aborted: aborted.Token);

        var hello = dial.HelloAsync();
        await release.Entered.Task.WaitAsync(HangGuard);

        refusalWrite.WriteEntered.IsCompleted.Should().BeFalse("the host writes its refusal only after the release, which the test holds open");
        rig.Slots.Releases.Should().ContainSingle().Which.Should().Be(new ReleaseCall(HostKey("garage"), HostId(minted), null));
        release.Gate.SetResult(true);
        await refusalWrite.WriteEntered.WaitAsync(HangGuard);
        Entries(rig, LogLevel.Warning, "the host slot could not be acquired").Should().Be(1);
        await EndRefusalAsync(aborted, dial, hello);
    }

    [Fact]
    public async Task A_host_slot_acquire_without_an_answer_in_five_seconds_is_released_by_id_before_host_slot_unknown_is_sent()
    {
        await using var rig = new Rig();
        rig.Slots.AcquireScript = async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new SlotAcquireResult.Full();
        };
        var release = HoldRelease(rig);
        var minted = Guid.NewGuid();
        var refusalWrite = new BlockedWriteStream();
        using var aborted = new CancellationTokenSource();
        var dial = rig.Open("garage", replicaId: minted, blockedWrite: refusalWrite, aborted: aborted.Token);

        var hello = dial.HelloAsync();
        await rig.Slots.NextAcquireEnteredAsync();
        release.Entered.Task.IsCompleted.Should().BeFalse("the acquire is held by the test and the fake clock");
        rig.Time.Advance(PoolDeadlines.HostSlotAcquire);
        await release.Entered.Task.WaitAsync(HangGuard);

        refusalWrite.WriteEntered.IsCompleted.Should().BeFalse("the host writes its refusal only after the release, which the test holds open");
        rig.Slots.Releases.Should().ContainSingle().Which.Should().Be(new ReleaseCall(HostKey("garage"), HostId(minted), null));
        release.Gate.SetResult(true);
        await refusalWrite.WriteEntered.WaitAsync(HangGuard);
        Entries(rig, LogLevel.Warning, "was not answered within 5 s").Should().Be(1);
        await EndRefusalAsync(aborted, dial, hello);
    }

    [Fact]
    public async Task A_release_that_does_not_answer_within_three_seconds_is_a_warning_and_the_refusal_still_follows()
    {
        await using var rig = new Rig();
        rig.Slots.NextAcquire = new SlotAcquireResult.Unknown();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Slots.CancellableReleaseScript = async (_, cancellationToken) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return true;
        };
        var dial = rig.Open("garage");

        var hello = dial.HelloAsync();
        await entered.Task.WaitAsync(HangGuard);
        hello.IsCompleted.Should().BeFalse("the dial is held by the release, which only the fake clock ends");
        rig.Time.Advance(PoolDeadlines.HostSlotRelease);

        (await hello.WaitAsync(HangGuard)).Refusal.Should().Be(PoolRefusals.HostSlotUnknown);
        await dial.Accept.WaitAsync(HangGuard);
        Entries(rig, LogLevel.Warning, "the host slot could not be released").Should().Be(1);
    }

    [Fact]
    public async Task A_grant_that_arrives_after_the_pool_gave_up_is_released_by_its_token()
    {
        await using var rig = new Rig();
        using var aborted = new CancellationTokenSource();
        var grant = new TaskCompletionSource<SlotAcquireResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Slots.AcquireScript = (_, _) => grant.Task;
        var minted = Guid.NewGuid();
        var dial = rig.Open("garage", replicaId: minted, aborted: aborted.Token);

        var hello = dial.HelloAsync();
        await rig.Slots.NextAcquireEnteredAsync();
        await aborted.CancelAsync();
        var token = Guid.NewGuid();
        grant.SetResult(new SlotAcquireResult.Acquired(token));

        await dial.Accept.Invoking(task => task.WaitAsync(HangGuard)).Should().ThrowAsync<OperationCanceledException>();
        await hello.Invoking(task => task.WaitAsync(HangGuard)).Should().ThrowAsync<PoolProtocolException>();
        rig.Slots.Releases.Should().ContainSingle().Which.Should().Be(new ReleaseCall(HostKey("garage"), HostId(minted), token));
        rig.Directory.TryGetLocal("garage").Should().BeNull();
    }

    [Fact]
    public async Task A_second_dial_for_a_pool_whose_first_dial_is_acquiring_is_refused_pool_already_connected_without_a_slot_call()
    {
        await using var rig = new Rig();
        var grant = new TaskCompletionSource<SlotAcquireResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Slots.AcquireScript = (_, _) => grant.Task;
        var first = rig.Open("garage");
        var firstHello = first.HelloAsync();
        await rig.Slots.NextAcquireEnteredAsync();

        var second = await rig.ConnectAsync("garage");
        await second.Accept.WaitAsync(HangGuard);

        second.Ack.Refusal.Should().Be(PoolRefusals.PoolAlreadyConnected);
        rig.Slots.Acquires.Should().ContainSingle("only the first dial asked for the slot");
        rig.Slots.Releases.Should().BeEmpty();
        grant.SetResult(new SlotAcquireResult.Full());
        (await firstHello.WaitAsync(HangGuard)).Refusal.Should().Be(PoolRefusals.PoolHostedElsewhere);
        await first.Accept.WaitAsync(HangGuard);
    }

    [Fact]
    public async Task A_dial_cancelled_by_the_stop_during_the_acquire_is_released_by_id_before_backend_stopping_is_sent()
    {
        await using var rig = new Rig();
        rig.Slots.AcquireScript = async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new SlotAcquireResult.Full();
        };
        var release = HoldRelease(rig);
        var minted = Guid.NewGuid();
        var refusalWrite = new BlockedWriteStream();
        using var aborted = new CancellationTokenSource();
        var dial = rig.Open("garage", replicaId: minted, blockedWrite: refusalWrite, aborted: aborted.Token);

        var hello = dial.HelloAsync();
        await rig.Slots.NextAcquireEnteredAsync();
        await rig.Lifetime.SignalStoppingAsync();
        await release.Entered.Task.WaitAsync(HangGuard);

        refusalWrite.WriteEntered.IsCompleted.Should().BeFalse("the host writes its refusal only after the release, which the test holds open");
        rig.Slots.Releases.Should().ContainSingle().Which.Should().Be(new ReleaseCall(HostKey("garage"), HostId(minted), null));
        release.Gate.SetResult(true);
        await refusalWrite.WriteEntered.WaitAsync(HangGuard);
        rig.Directory.Published.Should().BeEmpty();
        rig.Logs.Entries.Should().NotContain(entry => entry.Message.Contains("is closed", StringComparison.Ordinal), "a dial that was never admitted is not a closed session");
        await EndRefusalAsync(aborted, dial, hello);
    }

    [Fact]
    public async Task A_dial_cancelled_by_the_stop_during_the_acquire_is_answered_backend_stopping()
    {
        await using var rig = new Rig();
        rig.Slots.AcquireScript = async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new SlotAcquireResult.Full();
        };
        var dial = rig.Open("garage");

        var hello = dial.HelloAsync();
        await rig.Slots.NextAcquireEnteredAsync();
        await rig.Lifetime.SignalStoppingAsync();

        (await hello.WaitAsync(HangGuard)).Refusal.Should().Be(PoolRefusals.BackendStopping);
        await dial.Accept.WaitAsync(HangGuard);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("throws")]
    public async Task A_host_slot_that_gives_no_answer_refuses_host_slot_unknown(string how)
    {
        await using var rig = new Rig();
        if (how == "unknown")
        {
            rig.Slots.NextAcquire = new SlotAcquireResult.Unknown();
        }
        else
        {
            rig.Slots.AcquireFailure = new InvalidOperationException("the database is down");
        }

        var dial = await rig.ConnectAsync("garage");
        await dial.Accept.WaitAsync(HangGuard);

        dial.Ack.Refusal.Should().Be(PoolRefusals.HostSlotUnknown);
        rig.Directory.TryGetLocal("garage").Should().BeNull();
        rig.Slots.Releases.Should().ContainSingle().Which.Token.Should().BeNull();
    }

    [Fact]
    public async Task StopAsync_waits_for_a_release_that_runs_after_it_was_called_when_the_slot_is_already_being_freed()
    {
        await using var rig = new Rig(LongHeartbeatSeconds);
        var dial = await rig.ConnectAsync("garage");
        var replica = await rig.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);
        var lost = Rig.WhenCancelled(replica.Lost);
        await dial.ClosePeerAsync();
        await dial.Accept.WaitAsync(HangGuard);
        await rig.Time.WaitForTimerAsync(rig.Sessions.Grace);
        var release = HoldRelease(rig);
        rig.Time.Advance(rig.Sessions.Grace);
        await lost.WaitAsync(HangGuard);
        await release.Entered.Task.WaitAsync(HangGuard);

        var stop = rig.Sessions.StopAsync(CancellationToken.None);

        stop.IsCompleted.Should().BeFalse("the release of the slot being freed is still open and StopAsync waits for it");
        release.Gate.SetResult(true);
        await stop.WaitAsync(HangGuard);
    }

    [Fact]
    public async Task A_stop_after_admission_while_the_acknowledgement_is_written_releases_by_token_and_closes_the_stream()
    {
        await using var rig = new Rig();
        var blocked = new BlockedWriteStream();
        var release = HoldRelease(rig);
        var dial = rig.Open("garage", blockedWrite: blocked);

        var hello = dial.HelloAsync();
        await blocked.WriteEntered.WaitAsync(HangGuard);
        await rig.Lifetime.SignalStoppingAsync();
        await release.Entered.Task.WaitAsync(HangGuard);

        dial.Accept.IsCompleted.Should().BeFalse("the accept waits for the release, which the test holds open");
        var granted = rig.Slots.Granted.Should().ContainSingle().Which;
        rig.Slots.Releases.Should().ContainSingle().Which.Token.Should().Be(granted);
        release.Gate.SetResult(true);
        await dial.Accept.WaitAsync(HangGuard);
        var closed = await hello.Invoking(task => task.WaitAsync(HangGuard)).Should().ThrowAsync<PoolProtocolException>();
        closed.Which.Code.Should().Be(PoolRefusals.HandshakeClosed);
        await rig.Sessions.StopAsync(CancellationToken.None).WaitAsync(HangGuard);
        rig.Directory.Published.Should().BeEmpty();
        rig.Restarts("garage").Should().Be(0);
    }

    [Fact]
    public async Task A_close_during_the_acquire_is_released_by_id_and_answered_pool_unexpected()
    {
        await using var rig = new Rig();
        rig.Slots.AcquireScript = async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new SlotAcquireResult.Full();
        };
        var minted = Guid.NewGuid();
        var dial = rig.Open("garage", replicaId: minted);

        var hello = dial.HelloAsync();
        await rig.Slots.NextAcquireEnteredAsync();
        var closed = await rig.Sessions.CloseAsync("garage", "its token was rotated");

        closed.Should().BeTrue();
        (await hello.WaitAsync(HangGuard)).Refusal.Should().Be(PoolRefusals.PoolUnexpected);
        await dial.Accept.WaitAsync(HangGuard);
        rig.Slots.Releases.Should().ContainSingle().Which.Should().Be(new ReleaseCall(HostKey("garage"), HostId(minted), null));
        rig.Logs.Entries.Should().NotContain(entry => entry.Message.Contains("is closed", StringComparison.Ordinal), "a dial that was never admitted is not a closed session");
        rig.Directory.TryGetLocal("garage").Should().BeNull();
    }

    [Fact]
    public async Task A_live_session_renews_its_host_slot_every_renew_interval_with_the_token_it_was_granted()
    {
        await using var rig = new Rig(LongHeartbeatSeconds);
        var minted = Guid.NewGuid();
        var dial = await rig.ConnectAsync("garage", replicaId: minted);

        await TickAsync(rig);

        var renewal = rig.Slots.Renews.Should().ContainSingle().Which;
        renewal.Key.Should().Be(HostKey("garage"));
        renewal.Id.Should().Be(HostId(minted));
        renewal.Token.Should().Be(rig.Slots.Granted.Single());
        renewal.Ttl.Should().Be(rig.Slots.Acquires.Single().Ttl);
        dial.ShutdownReasons.Should().BeEmpty();
    }

    [Fact]
    public async Task A_renewal_that_is_unknown_keeps_the_session_warns_once_and_tells_when_it_answers_again()
    {
        await using var rig = new Rig(LongHeartbeatSeconds);
        var dial = await rig.ConnectAsync("garage");
        var replica = await rig.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);
        rig.Slots.RenewScript = (_, _) => Task.FromResult(SlotRenewResult.Unknown);

        await TickAsync(rig);
        await TickAsync(rig);
        rig.Slots.RenewScript = null;
        var recovered = rig.Logs.WhenLoggedAsync((level, message) => level == LogLevel.Information && message.Contains("renewed again", StringComparison.Ordinal));
        await TickAsync(rig);
        await recovered.WaitAsync(HangGuard);

        Entries(rig, LogLevel.Warning, "the host slot renewal ended without an answer").Should().Be(1);
        replica.Lost.IsCancellationRequested.Should().BeFalse();
        rig.Directory.TryGetLocal("garage").Should().BeSameAs(replica);
        dial.ShutdownReasons.Should().BeEmpty();
    }

    [Fact]
    public async Task A_renewal_that_throws_keeps_the_session_warns_once_and_tells_when_it_answers_again()
    {
        await using var rig = new Rig(LongHeartbeatSeconds);
        var dial = await rig.ConnectAsync("garage");
        var replica = await rig.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);
        rig.Slots.RenewScript = (_, _) => throw new InvalidOperationException("the database is down");

        await TickAsync(rig);
        await TickAsync(rig);
        rig.Slots.RenewScript = null;
        var recovered = rig.Logs.WhenLoggedAsync((level, message) => level == LogLevel.Information && message.Contains("renewed again", StringComparison.Ordinal));
        await TickAsync(rig);
        await recovered.WaitAsync(HangGuard);

        Entries(rig, LogLevel.Warning, "the host slot could not be renewed").Should().Be(1);
        replica.Lost.IsCancellationRequested.Should().BeFalse();
        rig.Directory.TryGetLocal("garage").Should().BeSameAs(replica);
        dial.ShutdownReasons.Should().BeEmpty();
    }

    [Theory]
    [InlineData(SlotRenewResult.Ended)]
    [InlineData(SlotRenewResult.NotServing)]
    public async Task A_renewal_that_ends_or_stops_serving_closes_the_live_session_with_the_reason_and_stops_the_loop(SlotRenewResult answer)
    {
        await using var rig = new Rig(LongHeartbeatSeconds);
        var dial = await rig.ConnectAsync("garage");
        var replica = await rig.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);
        var lost = Rig.WhenCancelled(replica.Lost);
        rig.Slots.RenewScript = (_, _) => Task.FromResult(answer);

        await TickAsync(rig);
        await dial.ShutdownRequested.WaitAsync(HangGuard);
        await dial.Accept.WaitAsync(HangGuard);
        await rig.Time.WaitForTimerAsync(rig.Sessions.Grace);
        rig.Time.Advance(RenewInterval);
        rig.Time.Advance(rig.Sessions.Grace - RenewInterval);
        await lost.WaitAsync(HangGuard);
        await rig.WhenHostSlotReleasedAsync("garage", replica);

        dial.ShutdownReasons.Should().ContainSingle().Which.Should().Be(HostSlotLostReason);
        Entries(rig, LogLevel.Information, $"is closed: {HostSlotLostReason}.").Should().Be(1);
        rig.Slots.Renews.Should().ContainSingle("the loop stopped at the answer");
        rig.Restarts("garage").Should().Be(0);
    }

    [Fact]
    public async Task A_session_in_its_grace_keeps_renewing_and_an_ended_answer_there_stops_the_loop_without_closing_anything()
    {
        await using var rig = new Rig(LongHeartbeatSeconds);
        var dial = await rig.ConnectAsync("garage");
        var replica = await rig.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);
        var lost = Rig.WhenCancelled(replica.Lost);
        await dial.ClosePeerAsync();
        await dial.Accept.WaitAsync(HangGuard);
        await rig.Time.WaitForTimerAsync(rig.Sessions.Grace);

        await TickAsync(rig);
        rig.Sessions.IsInGrace("garage").Should().BeTrue();
        rig.Slots.Renews.Should().ContainSingle("the slot is renewed while the session is in its grace");
        rig.Slots.RenewScript = (_, _) => Task.FromResult(SlotRenewResult.Ended);
        await TickAsync(rig);
        rig.Time.Advance(RenewInterval);
        rig.Time.Advance(rig.Sessions.Grace - 2 * RenewInterval);
        await lost.WaitAsync(HangGuard);
        await rig.WhenHostSlotReleasedAsync("garage", replica);

        rig.Slots.Renews.Should().HaveCount(2);
        rig.Logs.Entries.Should().NotContain(entry => entry.Message.Contains(HostSlotLostReason, StringComparison.Ordinal) && entry.Message.Contains("is closed", StringComparison.Ordinal));
        dial.ShutdownReasons.Should().BeEmpty();
    }

    [Fact]
    public async Task A_renewal_in_flight_when_the_slot_is_freed_ends_before_the_release_and_no_slot_call_follows_it()
    {
        await using var rig = new Rig(LongHeartbeatSeconds);
        var dial = await rig.ConnectAsync("garage");
        var replica = await rig.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);
        var lost = Rig.WhenCancelled(replica.Lost);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelledAtRelease = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Slots.ReleaseScript = _ =>
        {
            cancelledAtRelease.TrySetResult(cancelled.Task.IsCompleted);
            return Task.FromResult(true);
        };
        rig.Slots.RenewScript = async (_, cancellationToken) =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                cancelled.TrySetResult();
                throw;
            }

            return SlotRenewResult.Renewed;
        };

        await TickAsync(rig);
        await dial.ClosePeerAsync();
        await dial.Accept.WaitAsync(HangGuard);
        await rig.Time.WaitForTimerAsync(rig.Sessions.Grace);
        rig.Time.Advance(rig.Sessions.Grace);
        await lost.WaitAsync(HangGuard);
        await rig.WhenHostSlotReleasedAsync("garage", replica);

        await cancelled.Task.WaitAsync(HangGuard);
        (await cancelledAtRelease.Task.WaitAsync(HangGuard)).Should().BeTrue("the renewal in flight was cancelled before the release began");
        rig.Slots.Order.Select(call => call.Kind).Should().Equal("acquire", "renew", "release");
    }

    [Fact]
    public async Task StopAsync_returns_only_after_the_host_slot_is_released()
    {
        await using var rig = new Rig(LongHeartbeatSeconds);
        await rig.ConnectAsync("garage");
        var release = HoldRelease(rig);

        await rig.Lifetime.SignalStoppingAsync();
        var stop = rig.Sessions.StopAsync(CancellationToken.None);
        await release.Entered.Task.WaitAsync(HangGuard);

        stop.IsCompleted.Should().BeFalse("StopAsync waits for the release, which the test holds open");
        release.Gate.SetResult(true);
        await stop.WaitAsync(HangGuard);
        rig.Slots.Releases.Should().ContainSingle().Which.Token.Should().Be(rig.Slots.Granted.Single());
    }

    [Fact]
    public async Task The_host_slot_is_released_by_its_token_when_the_grace_ends_and_the_pool_can_connect_again()
    {
        await using var rig = new Rig(LongHeartbeatSeconds);
        var minted = Guid.NewGuid();
        var dial = await rig.ConnectAsync("garage", replicaId: minted);
        var replica = await rig.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);
        var lost = Rig.WhenCancelled(replica.Lost);
        await dial.ClosePeerAsync();
        await dial.Accept.WaitAsync(HangGuard);
        await rig.Time.WaitForTimerAsync(rig.Sessions.Grace);

        rig.Slots.Releases.Should().BeEmpty("the slot is held through the grace");
        rig.Time.Advance(rig.Sessions.Grace);
        await lost.WaitAsync(HangGuard);
        await rig.WhenHostSlotReleasedAsync("garage", replica);

        rig.Slots.Releases.Should().ContainSingle().Which.Should().Be(new ReleaseCall(HostKey("garage"), HostId(minted), rig.Slots.Granted.Single()));
        (await rig.ConnectAsync("garage")).Ack.Accepted.Should().BeTrue();
    }

    [Fact]
    public async Task A_redial_between_the_end_of_the_grace_and_the_release_is_refused_pool_hosted_elsewhere()
    {
        await using var rig = new Rig(LongHeartbeatSeconds);
        var dial = await rig.ConnectAsync("garage");
        var replica = await rig.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);
        var lost = Rig.WhenCancelled(replica.Lost);
        await dial.ClosePeerAsync();
        await dial.Accept.WaitAsync(HangGuard);
        await rig.Time.WaitForTimerAsync(rig.Sessions.Grace);
        var release = HoldRelease(rig);

        rig.Time.Advance(rig.Sessions.Grace);
        await lost.WaitAsync(HangGuard);
        await release.Entered.Task.WaitAsync(HangGuard);
        var redial = await rig.ConnectAsync("garage");
        await redial.Accept.WaitAsync(HangGuard);

        redial.Ack.Refusal.Should().Be(PoolRefusals.PoolHostedElsewhere);
        release.Gate.SetResult(true);
    }

    [Fact]
    public async Task A_host_slot_released_after_the_pool_was_lost_by_a_session_that_ended_with_a_close_is_freed_once()
    {
        await using var rig = new Rig(LongHeartbeatSeconds);
        var dial = await rig.ConnectAsync("garage");
        var replica = await rig.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);
        var lost = Rig.WhenCancelled(replica.Lost);

        await rig.Sessions.CloseAsync("garage", "its token was rotated");
        await dial.Accept.WaitAsync(HangGuard);
        await rig.Time.WaitForTimerAsync(rig.Sessions.Grace);
        rig.Time.Advance(rig.Sessions.Grace);
        await lost.WaitAsync(HangGuard);
        await rig.WhenHostSlotReleasedAsync("garage", replica);
        await rig.Sessions.StopAsync(CancellationToken.None).WaitAsync(HangGuard);

        rig.Slots.Releases.Should().ContainSingle("a slot is released at most once");
    }
}
