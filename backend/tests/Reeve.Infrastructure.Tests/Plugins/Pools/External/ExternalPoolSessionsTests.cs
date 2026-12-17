using Reeve.Tests.Shared;
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Domain.Entities;
using Reeve.Application.ReplicaStatus;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Tests.Cluster.Mutex;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.PluginAbstractions;
using Reeve.Application.Authorization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Handshake;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Protocol.Tests;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.External;

public sealed partial class ExternalPoolSessionsTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task An_admitted_hello_publishes_the_replica_of_its_pool_with_the_id_the_pool_minted()
    {
        await using var rig = new Rig();
        var minted = Guid.NewGuid();

        var dial = await rig.ConnectAsync("garage", replicaId: minted);

        dial.Ack.Accepted.Should().BeTrue();
        var replica = await rig.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);
        replica.PoolId.Should().Be("garage");
        replica.ReplicaId.Value.Should().Be(minted);
        replica.ProcessId.Should().Be(4242);
        rig.Directory.TryGetLocal("default").Should().BeNull();
        await dial.ClosePeerAsync();
        await dial.Accept.WaitAsync(HangGuard);
        rig.Logs.Entries.Should().Contain(entry => entry.Level == LogLevel.Information && entry.Message == $"Pool garage replica {minted} connected.");
        rig.Logs.Entries.Should().NotContain(entry => entry.Message.Contains("is running as process", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_acknowledgement_of_a_session_that_connects_carries_the_configured_heartbeat()
    {
        await using var rig = new Rig(heartbeatSeconds: 10);

        var dial = await rig.ConnectAsync("garage");

        dial.Ack.Accepted.Should().BeTrue();
        dial.Ack.HeartbeatSeconds.Should().Be(10);
    }

    [Fact]
    public async Task The_refusal_acknowledgement_while_the_backend_stops_carries_the_configured_heartbeat()
    {
        await using var rig = new Rig(heartbeatSeconds: 10);
        await rig.Lifetime.SignalStoppingAsync();

        var refused = await rig.ConnectAsync("garage");
        await refused.Accept.WaitAsync(HangGuard);

        refused.Ack.Refusal.Should().Be(PoolRefusals.BackendStopping);
        refused.Ack.HeartbeatSeconds.Should().Be(10);
    }

    [Fact]
    public async Task The_grace_follows_the_configured_heartbeat()
    {
        await using var rig = new Rig(heartbeatSeconds: 10);
        var dial = await rig.ConnectAsync("garage");
        var replica = await rig.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);
        var lost = Rig.WhenCancelled(replica.Lost);
        await dial.ClosePeerAsync();
        await dial.Accept.WaitAsync(HangGuard);
        await rig.Time.WaitForTimerAsync(rig.Sessions.Grace);

        rig.Sessions.Grace.Should().Be(TimeSpan.FromSeconds(45));
        rig.Time.Advance(TimeSpan.FromSeconds(30));
        rig.Sessions.IsInGrace("garage").Should().BeTrue("30 seconds is not the grace of a 10 second heartbeat");
        lost.IsCompleted.Should().BeFalse();

        rig.Time.Advance(TimeSpan.FromSeconds(15));
        await lost.WaitAsync(HangGuard);
        await rig.WhenHostSlotReleasedAsync("garage", replica);
        (await rig.ConnectAsync("garage")).Ack.Accepted.Should().BeTrue("the slot is free after 45 seconds");
    }

    [Fact]
    public async Task A_hello_for_another_pool_than_the_route_is_refused_pool_unexpected()
    {
        await using var rig = new Rig();

        var refused = await rig.ConnectAsync("garage", helloPoolId: "orchard");
        await refused.Accept.WaitAsync(HangGuard);

        refused.Ack.Accepted.Should().BeFalse();
        refused.Ack.Refusal.Should().Be(PoolRefusals.PoolUnexpected);
        rig.Directory.TryGetLocal("garage").Should().BeNull();
        rig.Directory.TryGetLocal("orchard").Should().BeNull();
        rig.Logs.Entries.Should().Contain(entry => entry.Level == LogLevel.Warning && entry.Message == "Pool garage refused a session: pool_unexpected.");
        (await rig.ConnectAsync("garage")).Ack.Accepted.Should().BeTrue("a refused hello takes no slot");
    }

    [Fact]
    public async Task A_second_hello_for_a_connected_pool_is_refused_pool_already_connected()
    {
        await using var rig = new Rig();
        var first = await rig.ConnectAsync("garage");
        var replica = await rig.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);

        var second = await rig.ConnectAsync("garage");
        await second.Accept.WaitAsync(HangGuard);

        first.Ack.Accepted.Should().BeTrue();
        second.Ack.Accepted.Should().BeFalse();
        second.Ack.Refusal.Should().Be(PoolRefusals.PoolAlreadyConnected);
        rig.Directory.TryGetLocal("garage").Should().BeSameAs(replica);
        replica.Lost.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task Two_hellos_at_once_for_one_pool_admit_exactly_one()
    {
        await using var rig = new Rig();
        var first = rig.Open("garage");
        var second = rig.Open("garage");
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var firstAck = Task.Run(async () =>
        {
            await go.Task;
            return await first.HelloAsync();
        });
        var secondAck = Task.Run(async () =>
        {
            await go.Task;
            return await second.HelloAsync();
        });
        go.SetResult();
        var acks = await Task.WhenAll(firstAck, secondAck).WaitAsync(HangGuard);

        var admitted = await rig.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);
        var refused = first.Ack.Accepted ? second : first;
        await refused.Accept.WaitAsync(HangGuard);
        acks.Count(ack => ack.Accepted).Should().Be(1);
        acks.Single(ack => !ack.Accepted).Refusal.Should().Be(PoolRefusals.PoolAlreadyConnected);
        rig.Directory.Published.Should().ContainSingle().Which.Should().BeSameAs(admitted);
    }

    [Fact]
    public async Task A_hello_whose_replica_id_is_published_is_refused_replica_unexpected()
    {
        await using var rig = new Rig();
        var minted = Guid.NewGuid();
        await rig.ConnectAsync("garage", replicaId: minted);
        await rig.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);

        var refused = await rig.ConnectAsync("orchard", replicaId: minted);
        await refused.Accept.WaitAsync(HangGuard);

        refused.Ack.Accepted.Should().BeFalse();
        refused.Ack.Refusal.Should().Be(PoolRefusals.ReplicaUnexpected);
        rig.Directory.TryGetLocal("orchard").Should().BeNull();
        (await rig.ConnectAsync("orchard")).Ack.Accepted.Should().BeTrue("a refused hello takes no slot");
    }

    [Fact]
    public async Task A_hello_whose_replica_id_belongs_to_a_slot_in_its_grace_is_refused_replica_unexpected()
    {
        await using var rig = new Rig();
        var minted = Guid.NewGuid();
        var first = await rig.ConnectAsync("garage", replicaId: minted);
        await first.ClosePeerAsync();
        await first.Accept.WaitAsync(HangGuard);
        await rig.Time.WaitForTimerAsync(rig.Sessions.Grace);

        var refused = await rig.ConnectAsync("orchard", replicaId: minted);
        await refused.Accept.WaitAsync(HangGuard);

        rig.Directory.TryGetLocal("garage").Should().BeNull("the replica of the slot in its grace is unpublished");
        refused.Ack.Accepted.Should().BeFalse();
        refused.Ack.Refusal.Should().Be(PoolRefusals.ReplicaUnexpected);
        rig.Directory.TryGetLocal("orchard").Should().BeNull();
    }

    [Fact]
    public async Task A_close_during_the_write_of_the_acknowledgement_logs_the_close_once()
    {
        await using var rig = new Rig();
        var blocked = new BlockedWriteStream();
        var dial = rig.Open("garage", blockedWrite: blocked);

        var ack = dial.HelloAsync();
        await blocked.WriteEntered.WaitAsync(HangGuard);
        var closed = await rig.Sessions.CloseAsync("garage", "its token was rotated");
        await dial.Accept.WaitAsync(HangGuard);

        closed.Should().BeTrue();
        var unanswered = await ack.Invoking(task => task.WaitAsync(HangGuard)).Should().ThrowAsync<PoolProtocolException>();
        unanswered.Which.Code.Should().Be(PoolRefusals.HandshakeClosed, "the acknowledgement was never written and the gateway closed the stream");
        rig.Logs.Entries.Count(entry => entry.Level == LogLevel.Information && entry.Message.StartsWith("Pool garage replica ", StringComparison.Ordinal) && entry.Message.EndsWith(" is closed: its token was rotated.", StringComparison.Ordinal)).Should().Be(1);
        (await rig.ConnectAsync("garage")).Ack.Accepted.Should().BeTrue("the slot is freed");
    }

    [Fact]
    public async Task A_build_that_differs_is_refused_build_mismatch_and_takes_no_slot()
    {
        await using var rig = new Rig();

        var refused = await rig.ConnectAsync("garage", build: "another-build");
        await refused.Accept.WaitAsync(HangGuard);

        refused.Ack.Accepted.Should().BeFalse();
        refused.Ack.Refusal.Should().Be(PoolRefusals.BuildMismatch);
        (await rig.ConnectAsync("garage")).Ack.Accepted.Should().BeTrue();
    }

    [Theory]
    [InlineData("another-build", "another-build")]
    [InlineData("build\r\n[2026-01-01] forged\u001b[31m\t!", "build[2026-01-01] forged[31m!")]
    public async Task A_build_mismatch_is_logged_with_both_builds_and_a_long_or_control_laden_build_is_cut(string sent, string stripped)
    {
        await using var rig = new Rig();
        var cut = (stripped + new string('x', 400))[..128];

        var refused = await rig.ConnectAsync("garage", build: sent + new string('x', 400));
        await refused.Accept.WaitAsync(HangGuard);

        var warning = rig.Logs.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning).Which.Message;
        warning.Should().Contain(PoolRefusals.BuildMismatch).And.Contain(PoolBuild.Current).And.Contain(cut);
        warning.Should().NotContain(cut + "x");
        warning.Any(char.IsControl).Should().BeFalse();
    }

    [Fact]
    public async Task After_the_session_ended_the_pool_is_unpublished_at_once_and_lost_only_after_the_grace()
    {
        await using var rig = new Rig();
        var dial = await rig.ConnectAsync("garage");
        var replica = await rig.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);
        var lost = Rig.WhenCancelled(replica.Lost);

        await dial.ClosePeerAsync();
        await dial.Accept.WaitAsync(HangGuard);
        await rig.Time.WaitForTimerAsync(rig.Sessions.Grace);

        rig.Directory.TryGetLocal("garage").Should().BeNull();
        rig.Time.Advance(rig.Sessions.Grace - TimeSpan.FromMilliseconds(1));
        replica.Lost.IsCancellationRequested.Should().BeFalse("the grace has not elapsed");
        lost.IsCompleted.Should().BeFalse();

        rig.Time.Advance(TimeSpan.FromMilliseconds(1));
        await lost.WaitAsync(HangGuard);
        replica.Lost.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task A_pool_is_in_its_grace_from_the_end_of_its_session_until_it_is_lost()
    {
        await using var rig = new Rig();
        var dial = await rig.ConnectAsync("garage");
        var replica = await rig.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);
        var lost = Rig.WhenCancelled(replica.Lost);
        rig.Sessions.IsInGrace("garage").Should().BeFalse("the session is live");
        rig.Sessions.IsInGrace("other").Should().BeFalse("no session of that pool exists");

        await dial.ClosePeerAsync();
        await dial.Accept.WaitAsync(HangGuard);
        await rig.Time.WaitForTimerAsync(rig.Sessions.Grace);

        rig.Sessions.IsInGrace("garage").Should().BeTrue();
        rig.Time.Advance(rig.Sessions.Grace);
        await lost.WaitAsync(HangGuard);
        await rig.WhenHostSlotReleasedAsync("garage", replica);
        (await rig.ConnectAsync("garage")).Ack.Accepted.Should().BeTrue();
        rig.Sessions.IsInGrace("garage").Should().BeFalse("the pool connected again");
    }

    [Fact]
    public async Task A_hello_during_the_grace_is_refused_and_one_after_lost_is_admitted()
    {
        await using var rig = new Rig();
        var dial = await rig.ConnectAsync("garage");
        var replica = await rig.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);
        var lost = Rig.WhenCancelled(replica.Lost);
        await dial.ClosePeerAsync();
        await dial.Accept.WaitAsync(HangGuard);
        await rig.Time.WaitForTimerAsync(rig.Sessions.Grace);

        var during = await rig.ConnectAsync("garage");
        await during.Accept.WaitAsync(HangGuard);
        rig.Time.Advance(rig.Sessions.Grace);
        await lost.WaitAsync(HangGuard);
        await rig.WhenHostSlotReleasedAsync("garage", replica);
        var after = await rig.ConnectAsync("garage");

        during.Ack.Accepted.Should().BeFalse();
        during.Ack.Refusal.Should().Be(PoolRefusals.PoolAlreadyConnected);
        after.Ack.Accepted.Should().BeTrue();
        var admitted = await rig.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);
        admitted.Should().NotBeSameAs(replica);
    }

    [Fact]
    public async Task Closing_a_pool_s_session_ends_it_and_the_grace_follows()
    {
        await using var rig = new Rig();
        var dial = await rig.ConnectAsync("garage");
        var replica = await rig.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);
        var lost = Rig.WhenCancelled(replica.Lost);

        var closed = await rig.Sessions.CloseAsync("garage", "its token was rotated");
        await dial.Accept.WaitAsync(HangGuard);
        await rig.Time.WaitForTimerAsync(rig.Sessions.Grace);

        closed.Should().BeTrue();
        rig.Directory.TryGetLocal("garage").Should().BeNull();
        replica.Lost.IsCancellationRequested.Should().BeFalse();
        rig.Logs.Entries.Should().Contain(entry => entry.Level == LogLevel.Information && entry.Message == $"Pool garage replica {replica.ReplicaId.Value} is closed: its token was rotated.");
        rig.Restarts("garage").Should().Be(0);
        rig.Time.Advance(rig.Sessions.Grace);
        await lost.WaitAsync(HangGuard);
    }

    [Fact]
    public async Task Closing_a_pool_without_a_session_answers_false()
    {
        await using var rig = new Rig();

        (await rig.Sessions.CloseAsync("garage", "its token was rotated")).Should().BeFalse();
    }

    [Fact]
    public async Task Closing_a_pool_during_its_grace_answers_false()
    {
        await using var rig = new Rig();
        var dial = await rig.ConnectAsync("garage");
        await dial.ClosePeerAsync();
        await dial.Accept.WaitAsync(HangGuard);
        await rig.Time.WaitForTimerAsync(rig.Sessions.Grace);

        (await rig.Sessions.CloseAsync("garage", "its token was rotated")).Should().BeFalse();
    }

    [Fact]
    public async Task A_close_sends_the_shutdown_with_its_reason_before_the_session_ends()
    {
        await using var rig = new Rig();
        var dial = await rig.ConnectAsync("garage");
        var replica = await rig.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);

        var closed = await rig.Sessions.CloseAsync("garage", "its token was rotated").WaitAsync(HangGuard);

        closed.Should().BeTrue();
        dial.ShutdownReasons.Should().Equal("its token was rotated");
        await dial.Accept.WaitAsync(HangGuard);
        rig.Logs.Entries.Should().Contain(entry => entry.Level == LogLevel.Information && entry.Message == $"Pool garage replica {replica.ReplicaId.Value} is closed: its token was rotated.");
        rig.Restarts("garage").Should().Be(0);
    }

    [Fact]
    public async Task A_close_of_a_pool_that_does_not_answer_ends_the_session_after_5_s()
    {
        await using var rig = new Rig();
        var dial = await rig.ConnectAsync("garage", answersShutdown: false);
        await rig.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);

        var closing = rig.Sessions.CloseAsync("garage", "the pool was deleted");
        await dial.ShutdownRequested.WaitAsync(HangGuard);
        closing.IsCompleted.Should().BeFalse("the pool has not answered and the bound has not elapsed");
        dial.Accept.IsCompleted.Should().BeFalse("the session ends when the request is answered or the bound elapsed");
        rig.Time.Advance(ExternalPoolSessions.ShutdownBound);

        (await closing.WaitAsync(HangGuard)).Should().BeTrue();
        await dial.Accept.WaitAsync(HangGuard);
        dial.ShutdownReasons.Should().Equal("the pool was deleted");
        rig.Directory.TryGetLocal("garage").Should().BeNull();
        rig.Restarts("garage").Should().Be(0);
    }

    [Fact]
    public async Task A_close_during_the_grace_sends_nothing()
    {
        await using var rig = new Rig();
        var dial = await rig.ConnectAsync("garage");
        await dial.ClosePeerAsync();
        await dial.Accept.WaitAsync(HangGuard);
        await rig.Time.WaitForTimerAsync(rig.Sessions.Grace);

        var closed = await rig.Sessions.CloseAsync("garage", "its token was rotated").WaitAsync(HangGuard);

        closed.Should().BeFalse();
        dial.ShutdownReasons.Should().BeEmpty();
        dial.ShutdownRequested.IsCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task A_stop_and_a_close_at_the_same_moment_send_one_reason()
    {
        await using var rig = new Rig();
        var dial = await rig.ConnectAsync("garage");
        var replica = await rig.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var closing = Task.Run(async () =>
        {
            await go.Task;
            return await rig.Sessions.CloseAsync("garage", "its token was rotated");
        });
        var stopping = Task.Run(async () =>
        {
            await go.Task;
            await rig.Lifetime.SignalStoppingAsync();
        });
        go.SetResult();
        await Task.WhenAll(closing, stopping).WaitAsync(HangGuard);
        await dial.Accept.WaitAsync(HangGuard);

        var reason = dial.ShutdownReasons.Should().ContainSingle().Subject;
        reason.Should().BeOneOf("its token was rotated", "the backend is stopping");
        rig.Logs.Entries.Count(entry => entry.Level == LogLevel.Information && entry.Message == $"Pool garage replica {replica.ReplicaId.Value} is closed: {reason}.").Should().Be(1);
        rig.Logs.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task A_close_that_lands_the_moment_the_replica_is_published_sends_its_reason()
    {
        await using var rig = new Rig();
        var closing = new TaskCompletionSource<Task<bool>>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var observation = rig.Directory.Observe(replica =>
        {
            if (replica.PoolId == "garage" && !closing.Task.IsCompleted)
            {
                closing.SetResult(rig.Sessions.CloseAsync("garage", "its token was rotated"));
            }
        });

        var dial = await rig.ConnectAsync("garage");
        var close = await closing.Task.WaitAsync(HangGuard);

        (await close.WaitAsync(HangGuard)).Should().BeTrue();
        await dial.Accept.WaitAsync(HangGuard);
        dial.ShutdownReasons.Should().Equal("its token was rotated");
        rig.Logs.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task The_reason_of_a_closed_replica_is_handed_out_once()
    {
        await using var rig = new Rig();
        var closedDial = await rig.ConnectAsync("garage");
        var closedReplica = await rig.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);
        var openDial = await rig.ConnectAsync("orchard");
        var openReplica = await rig.Directory.WaitForLocalAsync("orchard", CancellationToken.None).WaitAsync(HangGuard);

        await rig.Sessions.CloseAsync("garage", "its token was rotated").WaitAsync(HangGuard);
        await closedDial.Accept.WaitAsync(HangGuard);

        rig.Sessions.TryTakeCloseReason(openReplica.ReplicaId, out var none).Should().BeFalse();
        none.Should().BeNull();
        rig.Sessions.TryTakeCloseReason(closedReplica.ReplicaId, out var reason).Should().BeTrue();
        reason.Should().Be("its token was rotated");
        rig.Sessions.TryTakeCloseReason(closedReplica.ReplicaId, out var again).Should().BeFalse();
        again.Should().BeNull();
        openDial.ShutdownReasons.Should().BeEmpty();
    }

    [Fact]
    public async Task A_peer_that_closes_after_its_hello_was_admitted_frees_the_slot()
    {
        await using var rig = new Rig();
        var broken = rig.Open("garage", unwritable: true);

        var ack = broken.HelloAsync();
        await broken.Accept.WaitAsync(HangGuard);

        var unanswered = await ack.Invoking(task => task.WaitAsync(HangGuard)).Should().ThrowAsync<PoolProtocolException>();
        unanswered.Which.Code.Should().Be(PoolRefusals.HandshakeClosed, "the acknowledgement could not be written and the gateway closed the stream");
        rig.Directory.TryGetLocal("garage").Should().BeNull();
        (await rig.ConnectAsync("garage")).Ack.Accepted.Should().BeTrue("the slot its own admit took is freed");
    }

    [Fact]
    public async Task When_the_host_begins_to_stop_the_pool_reads_a_shutdown_request_and_its_session_ends()
    {
        await using var rig = new Rig();
        var dial = await rig.ConnectAsync("garage", answersShutdown: true);
        var replica = await rig.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);

        await rig.Lifetime.SignalStoppingAsync();
        await dial.ShutdownRequested.WaitAsync(HangGuard);
        await dial.Accept.WaitAsync(HangGuard);

        rig.Directory.TryGetLocal("garage").Should().BeNull();
        replica.Lost.IsCancellationRequested.Should().BeFalse("Lost waits for StopAsync");
        rig.Restarts("garage").Should().Be(0);
        rig.Logs.Entries.Should().Contain(entry => entry.Level == LogLevel.Information && entry.Message == $"Pool garage replica {replica.ReplicaId.Value} is closed: the backend is stopping.");
        rig.Logs.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task The_shutdown_request_of_a_stopping_host_is_sent_while_every_urgent_place_is_taken()
    {
        await using var rig = new Rig();
        var dial = await rig.ConnectAsync("garage");
        var replica = await rig.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);
        var holding = Enumerable.Range(0, PoolCallLimits.MaxUrgentOutstanding)
            .Select(_ => replica.Caller.CallAsync(
                Dial.ParkTarget,
                new PoolEmpty(),
                PoolProtocolJson.Default.PoolEmpty,
                PoolProtocolJson.Default.PoolEmpty,
                new PoolCallOptions(Class: PoolCallClass.Urgent),
                CancellationToken.None))
            .ToList();
        await dial.WaitForParkedAsync(PoolCallLimits.MaxUrgentOutstanding).WaitAsync(HangGuard);
        dial.HoldShutdownAnswer();

        await rig.Lifetime.SignalStoppingAsync();
        await dial.ShutdownRequested.WaitAsync(HangGuard);

        dial.ParkedAtShutdown.Should().Be(PoolCallLimits.MaxUrgentOutstanding);
        dial.ReleaseParked(PoolCallLimits.MaxUrgentOutstanding);
        await Task.WhenAll(holding).WaitAsync(HangGuard);
        dial.AnswerShutdown();
        await dial.Accept.WaitAsync(HangGuard);
    }

    [Fact]
    public async Task A_lost_session_is_counted_on_the_restart_counter_of_the_meter_the_host_exports()
    {
        await using var rig = new Rig();
        var measured = new List<(string Meter, string Instrument, long Value, string? PoolId)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, subscription) =>
        {
            if (ReferenceEquals(instrument.Meter.Scope, rig.Metrics))
            {
                subscription.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            var poolId = tags.ToArray().Where(tag => tag.Key == "pool_id").Select(tag => tag.Value as string).SingleOrDefault();
            lock (measured)
            {
                measured.Add((instrument.Meter.Name, instrument.Name, value, poolId));
            }
        });
        listener.Start();
        var dial = await rig.ConnectAsync("garage");
        await rig.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);

        await dial.ClosePeerAsync();
        await dial.Accept.WaitAsync(HangGuard);

        lock (measured)
        {
            measured.Should().Equal([(PoolMeters.MeterName, "reeve_pool_restarts_total", 1L, "garage")]);
        }
    }

    [Fact]
    public async Task A_pool_that_does_not_answer_the_shutdown_request_is_ended_at_the_bound()
    {
        await using var rig = new Rig();
        var dial = await rig.ConnectAsync("garage", answersShutdown: false);
        await rig.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);

        await rig.Lifetime.SignalStoppingAsync();
        await dial.ShutdownRequested.WaitAsync(HangGuard);
        dial.Accept.IsCompleted.Should().BeFalse("the pool has not answered and the bound has not elapsed");
        rig.Time.Advance(TimeSpan.FromSeconds(5));
        await dial.Accept.WaitAsync(HangGuard);

        rig.Directory.TryGetLocal("garage").Should().BeNull();
        rig.Restarts("garage").Should().Be(0);
    }

    [Fact]
    public async Task A_hello_after_the_host_began_to_stop_is_refused_backend_stopping()
    {
        await using var rig = new Rig();
        await rig.Lifetime.SignalStoppingAsync();

        var refused = await rig.ConnectAsync("garage");
        await refused.Accept.WaitAsync(HangGuard);

        refused.Ack.Accepted.Should().BeFalse();
        refused.Ack.Refusal.Should().Be(PoolRefusals.BackendStopping);
        rig.Directory.TryGetLocal("garage").Should().BeNull();
    }

    [Fact]
    public async Task StopAsync_after_the_stopping_signal_cancels_lost_of_every_replica_before_it_returns()
    {
        await using var rig = new Rig();
        var garage = await rig.ConnectAsync("garage");
        var orchard = await rig.ConnectAsync("orchard");
        var garageReplica = await rig.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);
        var orchardReplica = await rig.Directory.WaitForLocalAsync("orchard", CancellationToken.None).WaitAsync(HangGuard);

        await rig.Lifetime.SignalStoppingAsync();
        await garage.Accept.WaitAsync(HangGuard);
        await orchard.Accept.WaitAsync(HangGuard);
        garageReplica.Lost.IsCancellationRequested.Should().BeFalse();
        await rig.Sessions.StopAsync(CancellationToken.None).WaitAsync(HangGuard);

        garageReplica.Lost.IsCancellationRequested.Should().BeTrue();
        orchardReplica.Lost.IsCancellationRequested.Should().BeTrue();
        rig.Directory.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task StopAsync_without_the_stopping_signal_ends_a_live_session_and_cancels_lost()
    {
        await using var rig = new Rig();
        var dial = await rig.ConnectAsync("garage");
        var replica = await rig.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);

        await rig.Sessions.StopAsync(CancellationToken.None).WaitAsync(HangGuard);

        await dial.Accept.WaitAsync(HangGuard);
        replica.Lost.IsCancellationRequested.Should().BeTrue();
        rig.Directory.TryGetLocal("garage").Should().BeNull();
        rig.Restarts("garage").Should().Be(0);
    }

    [Fact]
    public async Task StopAsync_during_the_grace_cancels_lost_at_once()
    {
        await using var rig = new Rig();
        var dial = await rig.ConnectAsync("garage");
        var replica = await rig.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);
        await dial.ClosePeerAsync();
        await dial.Accept.WaitAsync(HangGuard);
        await rig.Time.WaitForTimerAsync(rig.Sessions.Grace);
        replica.Lost.IsCancellationRequested.Should().BeFalse();

        await rig.Sessions.StopAsync(CancellationToken.None).WaitAsync(HangGuard);

        replica.Lost.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task A_lost_session_counts_a_restart_for_its_pool_and_a_closed_one_does_not()
    {
        await using var rig = new Rig();
        var garage = await rig.ConnectAsync("garage");
        var orchard = await rig.ConnectAsync("orchard");
        await rig.Directory.WaitForLocalAsync("orchard", CancellationToken.None).WaitAsync(HangGuard);

        await garage.ClosePeerAsync();
        await garage.Accept.WaitAsync(HangGuard);
        await rig.Sessions.CloseAsync("orchard", "its token was rotated");
        await orchard.Accept.WaitAsync(HangGuard);

        rig.Restarts("garage").Should().Be(1);
        rig.Restarts("orchard").Should().Be(0);
        rig.Logs.Entries.Should().Contain(entry => entry.Level == LogLevel.Warning && entry.Message.StartsWith("Pool garage replica ", StringComparison.Ordinal) && entry.Message.EndsWith("is not connected: its session ended (PeerClosed).", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Closing_a_session_and_its_peer_closing_at_once_end_it_exactly_once_and_count_a_restart_only_when_the_peer_ended_it()
    {
        await using var rig = new Rig();
        var dial = await rig.ConnectAsync("garage");
        await rig.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var closing = Task.Run(async () =>
        {
            await go.Task;
            return await rig.Sessions.CloseAsync("garage", "its token was rotated");
        });
        var peer = Task.Run(async () =>
        {
            await go.Task;
            await dial.ClosePeerAsync();
        });
        go.SetResult();
        await Task.WhenAll(closing, peer).WaitAsync(HangGuard);
        await dial.Accept.WaitAsync(HangGuard);
        await rig.Time.WaitForTimerAsync(rig.Sessions.Grace);

        var warnings = rig.Logs.Entries.Count(entry => entry.Level == LogLevel.Warning && entry.Message.Contains("is not connected", StringComparison.Ordinal));
        var closed = rig.Logs.Entries.Count(entry => entry.Level == LogLevel.Information && entry.Message.Contains("is closed", StringComparison.Ordinal));
        (warnings + closed).Should().Be(1, "one end is reported once");
        rig.Restarts("garage").Should().Be(warnings);
        rig.Directory.TryGetLocal("garage").Should().BeNull();
    }

    [Fact]
    public async Task The_stopping_signal_and_the_peer_closing_at_once_end_the_session_once_and_StopAsync_cancels_lost()
    {
        await using var rig = new Rig();
        var dial = await rig.ConnectAsync("garage");
        var replica = await rig.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var stopping = Task.Run(async () =>
        {
            await go.Task;
            await rig.Lifetime.SignalStoppingAsync();
        });
        var peer = Task.Run(async () =>
        {
            await go.Task;
            await dial.ClosePeerAsync();
        });
        go.SetResult();
        await Task.WhenAll(stopping, peer).WaitAsync(HangGuard);
        await dial.Accept.WaitAsync(HangGuard);
        await rig.Sessions.StopAsync(CancellationToken.None).WaitAsync(HangGuard);

        replica.Lost.IsCancellationRequested.Should().BeTrue();
        rig.Directory.TryGetLocal("garage").Should().BeNull();
        var warnings = rig.Logs.Entries.Count(entry => entry.Level == LogLevel.Warning && entry.Message.Contains("is not connected", StringComparison.Ordinal));
        var closed = rig.Logs.Entries.Count(entry => entry.Level == LogLevel.Information && entry.Message.Contains("is closed", StringComparison.Ordinal));
        (warnings + closed).Should().Be(1, "one end is reported once");
        rig.Restarts("garage").Should().Be(warnings);
    }

    [Fact]
    public async Task The_stopping_signal_and_a_hello_in_its_handshake_at_once_leave_no_live_session_after_StopAsync()
    {
        await using var rig = new Rig();
        var dial = rig.Open("garage");
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var hello = Task.Run(async () =>
        {
            await go.Task;
            try
            {
                var answer = await dial.HelloAsync();
                return answer.Accepted ? "accepted" : answer.Refusal!;
            }
            catch (PoolProtocolException closed)
            {
                return closed.Code;
            }
        });
        var stopping = Task.Run(async () =>
        {
            await go.Task;
            await rig.Lifetime.SignalStoppingAsync();
        });
        go.SetResult();
        var outcome = await hello.WaitAsync(HangGuard);
        await stopping.WaitAsync(HangGuard);
        await dial.Accept.WaitAsync(HangGuard);
        await rig.Sessions.StopAsync(CancellationToken.None).WaitAsync(HangGuard);

        outcome.Should().BeOneOf(["accepted", PoolRefusals.BackendStopping, PoolRefusals.HandshakeClosed], "a hello is admitted before the signal, refused after it, or admitted and then cut by the stop while the acknowledgement is written");
        rig.Directory.Published.Should().BeEmpty();
        (await rig.Sessions.CloseAsync("garage", "its token was rotated")).Should().BeFalse();
        rig.Restarts("garage").Should().Be(0);
        rig.Logs.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Warning && entry.Message.Contains("is not connected", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_stopping_signal_ends_a_handshake_that_no_hello_has_reached()
    {
        await using var rig = new Rig();
        var dial = rig.Open("garage");

        await rig.Lifetime.SignalStoppingAsync();

        await dial.Accept.WaitAsync(HangGuard);
        await rig.Sessions.StopAsync(CancellationToken.None).WaitAsync(HangGuard);
        var answer = await dial.HelloAsync().WaitAsync(HangGuard);
        answer.Accepted.Should().BeFalse();
        answer.Refusal.Should().Be(PoolRefusals.BackendStopping);
        rig.Directory.Published.Should().BeEmpty();
        rig.Sessions.IsInGrace("garage").Should().BeFalse();
        rig.Logs.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task A_close_during_an_admitted_handshake_answers_true_and_the_session_never_goes_live()
    {
        await using var rig = new Rig();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dial = rig.Open("garage", handshakeAccepted: async () =>
        {
            entered.TrySetResult();
            await release.Task;
        });

        var ack = dial.HelloAsync();
        await entered.Task.WaitAsync(HangGuard);
        var closed = await rig.Sessions.CloseAsync("garage", "its token was rotated");
        release.SetResult();
        await dial.Accept.WaitAsync(HangGuard);
        await ack.WaitAsync(HangGuard);

        closed.Should().BeTrue("an admitted hello is a session to close");
        rig.Directory.Published.Should().BeEmpty();
        rig.Restarts("garage").Should().Be(0);
        rig.Logs.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Warning);
        (await rig.ConnectAsync("garage")).Ack.Accepted.Should().BeTrue("the slot of the closed handshake is free");
    }

    [Fact]
    public async Task A_close_during_an_admitted_handshake_logs_the_close_once()
    {
        await using var rig = new Rig();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dial = rig.Open("garage", handshakeAccepted: async () =>
        {
            entered.TrySetResult();
            await release.Task;
        });

        var ack = dial.HelloAsync();
        await entered.Task.WaitAsync(HangGuard);
        await rig.Sessions.CloseAsync("garage", "its token was rotated");
        release.SetResult();
        await dial.Accept.WaitAsync(HangGuard);
        await ack.WaitAsync(HangGuard);

        rig.Logs.Entries.Count(entry => entry.Level == LogLevel.Information && entry.Message.StartsWith("Pool garage replica ", StringComparison.Ordinal) && entry.Message.EndsWith(" is closed: its token was rotated.", StringComparison.Ordinal)).Should().Be(1);
    }

    [Fact]
    public async Task A_hello_for_a_pool_that_was_closed_after_its_dial_began_is_refused_pool_unexpected()
    {
        await using var rig = new Rig();
        var dial = rig.Open("garage");

        var closed = await rig.Sessions.CloseAsync("garage", "its token was rotated");
        var ack = await dial.HelloAsync().WaitAsync(HangGuard);
        await dial.Accept.WaitAsync(HangGuard);

        closed.Should().BeFalse("there was no session to close");
        ack.Accepted.Should().BeFalse();
        ack.Refusal.Should().Be(PoolRefusals.PoolUnexpected);
        rig.Directory.Published.Should().BeEmpty();
        (await rig.ConnectAsync("garage")).Ack.Accepted.Should().BeTrue("a dial that began after the close is admitted");
    }

    [Fact]
    public async Task A_stamp_taken_before_a_close_refuses_the_hello_of_an_accept_that_started_after_the_close()
    {
        await using var rig = new Rig();
        var stamp = rig.Sessions.CloseStamp("garage");

        await rig.Sessions.CloseAsync("garage", "its token was rotated");
        var dial = rig.Open("garage", closeStamp: stamp);
        var ack = await dial.HelloAsync().WaitAsync(HangGuard);
        await dial.Accept.WaitAsync(HangGuard);

        ack.Accepted.Should().BeFalse();
        ack.Refusal.Should().Be(PoolRefusals.PoolUnexpected);
        rig.Directory.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task A_dial_that_took_its_stamp_and_resolved_the_old_hash_is_refused_when_the_rotation_runs_to_its_end_before_its_hello()
    {
        await using var rig = new Rig();
        var options = new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase($"pool-rotation-{Guid.NewGuid():N}").Options;
        await using var db = new ReeveDbContext(options);
        var current = PoolTokens.Generate();
        db.PluginPools.Add(PluginPool.ForApplication("garage", "Garage", current.Hash, "protected-garage", Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(DateTimeOffset.UnixEpoch);
        var service = new PluginPoolService(
            db, Substitute.For<IAuthorizationService>(), clock, new PluginRegistry(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([])),
            rig.Directory, Substitute.For<IConfigView<PluginTypeState>>(), DeploymentCapabilities.All, rig.Directory, rig.Sessions,
            Substitute.For<IOwnershipCoordinationMode>(), Substitute.For<IPoolPlacements>(), new PoolFailures(),
            new ReplicaIdentity("replica-A"), () => Substitute.For<IPoolHostTable>(), () => Substitute.For<IPoolHostRefusals>(), () => NoAssignmentForward.Instance, new FixedPartsPlacement(),
            Substitute.For<Reeve.Infrastructure.Applications.IWorkloadApplicationService>(), FixedPluginPoolWorkloads.Tokens(),
            Substitute.For<Reeve.Workloads.Abstractions.IWorkloadInstanceRepository>(), Substitute.For<Reeve.Workloads.Abstractions.IWorkloadOperationsService>(), Substitute.For<Reeve.Workloads.Abstractions.IActiveWorkloadIntentProvider>(), () => Reeve.Tests.Shared.NoPoolClients.Instance);
        var stamp = rig.Sessions.CloseStamp("garage");
        var currentHash = PoolTokens.Hash(current.Raw);
        var resolvedBeforeRotation = await db.PluginPools.AsNoTracking()
            .Where(pool => pool.TokenHash == currentHash).Select(pool => pool.Id).SingleOrDefaultAsync();
        var dial = rig.Open("garage", closeStamp: stamp);

        await service.RotateTokenAsync(Guid.NewGuid(), "garage").WaitAsync(HangGuard);
        var ack = await dial.HelloAsync().WaitAsync(HangGuard);
        await dial.Accept.WaitAsync(HangGuard);

        resolvedBeforeRotation.Should().Be("garage", "the dial resolved the old token before the rotation");
        ack.Accepted.Should().BeFalse();
        ack.Refusal.Should().Be(PoolRefusals.PoolUnexpected);
        rig.Directory.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task A_dial_that_reads_the_hash_at_the_moment_the_close_begins_finds_the_old_token_already_revoked()
    {
        await using var rig = new Rig();
        var options = new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase($"pool-rotation-{Guid.NewGuid():N}").Options;
        await using var db = new ReeveDbContext(options);
        await using var reader = new ReeveDbContext(options);
        var current = PoolTokens.Generate();
        db.PluginPools.Add(PluginPool.ForApplication("garage", "Garage", current.Hash, "protected-garage", Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(DateTimeOffset.UnixEpoch);
        var currentHash = PoolTokens.Hash(current.Raw);
        string? resolvedAtClose = "not read";
        var sessions = Substitute.For<IExternalPoolSessions>();
        sessions.CloseAsync("garage", Arg.Any<string>()).Returns(async _ =>
        {
            resolvedAtClose = await reader.PluginPools.AsNoTracking()
                .Where(pool => pool.TokenHash == currentHash).Select(pool => pool.Id).SingleOrDefaultAsync();
            return await rig.Sessions.CloseAsync("garage", "its token was rotated");
        });
        var service = new PluginPoolService(
            db, Substitute.For<IAuthorizationService>(), clock, new PluginRegistry(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([])),
            rig.Directory, Substitute.For<IConfigView<PluginTypeState>>(), DeploymentCapabilities.All, rig.Directory, sessions,
            Substitute.For<IOwnershipCoordinationMode>(), Substitute.For<IPoolPlacements>(), new PoolFailures(),
            new ReplicaIdentity("replica-A"), () => Substitute.For<IPoolHostTable>(), () => Substitute.For<IPoolHostRefusals>(), () => NoAssignmentForward.Instance, new FixedPartsPlacement(),
            Substitute.For<Reeve.Infrastructure.Applications.IWorkloadApplicationService>(), FixedPluginPoolWorkloads.Tokens(),
            Substitute.For<Reeve.Workloads.Abstractions.IWorkloadInstanceRepository>(), Substitute.For<Reeve.Workloads.Abstractions.IWorkloadOperationsService>(), Substitute.For<Reeve.Workloads.Abstractions.IActiveWorkloadIntentProvider>(), () => Reeve.Tests.Shared.NoPoolClients.Instance);

        await service.RotateTokenAsync(Guid.NewGuid(), "garage").WaitAsync(HangGuard);

        resolvedAtClose.Should().BeNull("a dial that takes its stamp once the close has begun must find the old token already revoked");
    }

    [Fact]
    public async Task A_stop_during_an_admitted_handshake_ends_it_without_a_restart_and_without_a_live_session()
    {
        await using var rig = new Rig();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dial = rig.Open("garage", handshakeAccepted: async () =>
        {
            entered.TrySetResult();
            await release.Task;
        });

        var ack = dial.HelloAsync();
        await entered.Task.WaitAsync(HangGuard);
        var stopped = rig.Sessions.StopAsync(CancellationToken.None);
        release.SetResult();
        await stopped.WaitAsync(HangGuard);
        await dial.Accept.WaitAsync(HangGuard);
        await ack.WaitAsync(HangGuard);

        rig.Directory.Published.Should().BeEmpty();
        rig.Restarts("garage").Should().Be(0);
        rig.Logs.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task A_callback_after_the_acknowledgement_that_throws_frees_the_slot()
    {
        await using var rig = new Rig();
        var dial = rig.Open("garage", handshakeAccepted: () => throw new InvalidOperationException("the permit could not be refunded"));

        await dial.HelloAsync().WaitAsync(HangGuard);
        var failure = await Record.ExceptionAsync(() => dial.Accept.WaitAsync(HangGuard));

        failure.Should().BeOfType<InvalidOperationException>();
        rig.Directory.Published.Should().BeEmpty();
        (await rig.ConnectAsync("garage")).Ack.Accepted.Should().BeTrue("the slot of the failed callback is free");
    }

    [Fact]
    public async Task A_lost_session_logs_one_warning_for_its_end()
    {
        await using var rig = new Rig();
        var dial = await rig.ConnectAsync("garage");
        await rig.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);

        await dial.ClosePeerAsync();
        await dial.Accept.WaitAsync(HangGuard);
        await rig.Sessions.StopAsync(CancellationToken.None).WaitAsync(HangGuard);

        var warnings = rig.Logs.Entries.Where(entry => entry.Level >= LogLevel.Warning).ToArray();
        warnings.Should().HaveCount(1);
        warnings[0].Message.Should().EndWith("is not connected: its session ended (PeerClosed).");
    }

    private static IReadOnlyDictionary<string, string> Hashes(params (string PoolId, string Hash)[] rows) =>
        rows.ToDictionary(row => row.PoolId, row => row.Hash, StringComparer.Ordinal);

    private static Func<CancellationToken, Task<string?>> Answers(string? hash) => _ => Task.FromResult(hash);

    private static bool IsClosedLog(RecordingLoggerProvider logs, string reason) =>
        logs.Entries.Count(entry => entry.Level == LogLevel.Information
            && entry.Message.StartsWith("Pool garage replica ", StringComparison.Ordinal)
            && entry.Message.EndsWith($" is closed: {reason}.", StringComparison.Ordinal)) == 1;

    private static void AssertSessionStillOpen(Rig rig, Dial dial, PoolReplica replica, long stampBefore)
    {
        dial.ShutdownReasons.Should().BeEmpty();
        rig.Sessions.TryTakeCloseReason(replica.ReplicaId, out _).Should().BeFalse();
        rig.Sessions.CloseStamp("garage").Should().Be(stampBefore);
        rig.Directory.TryGetLocal("garage").Should().NotBeNull();
        dial.Accept.IsCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task A_live_session_whose_pool_has_another_hash_is_sent_the_rotation_shutdown_and_goes_the_way_of_a_close()
    {
        await using var rig = new Rig();
        var dial = rig.Open("garage", tokenHash: "hash-a");
        await dial.HelloAsync().WaitAsync(HangGuard);
        var replica = await rig.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);
        var stampBefore = rig.Sessions.CloseStamp("garage");

        await rig.Sessions.CloseRevokedAsync(Hashes(("garage", "hash-b")), CancellationToken.None).WaitAsync(HangGuard);
        await dial.Accept.WaitAsync(HangGuard);

        dial.ShutdownReasons.Should().Equal("its token was rotated");
        rig.Sessions.TryTakeCloseReason(replica.ReplicaId, out var reason).Should().BeTrue();
        reason.Should().Be("its token was rotated");
        rig.Sessions.CloseStamp("garage").Should().Be(stampBefore + 1);
        rig.Sessions.IsInGrace("garage").Should().BeTrue();
        rig.Directory.TryGetLocal("garage").Should().BeNull();
        rig.Restarts("garage").Should().Be(0);
        IsClosedLog(rig.Logs, "its token was rotated").Should().BeTrue();
    }

    [Fact]
    public async Task A_live_session_whose_pool_is_absent_from_the_map_is_sent_the_deletion_shutdown()
    {
        await using var rig = new Rig();
        var dial = rig.Open("garage", tokenHash: "hash-a");
        await dial.HelloAsync().WaitAsync(HangGuard);
        var replica = await rig.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);

        await rig.Sessions.CloseRevokedAsync(Hashes(("orchard", "hash-a")), CancellationToken.None).WaitAsync(HangGuard);
        await dial.Accept.WaitAsync(HangGuard);

        dial.ShutdownReasons.Should().Equal("the pool was deleted");
        rig.Sessions.TryTakeCloseReason(replica.ReplicaId, out var reason).Should().BeTrue();
        reason.Should().Be("the pool was deleted");
        rig.Sessions.IsInGrace("garage").Should().BeTrue();
        IsClosedLog(rig.Logs, "the pool was deleted").Should().BeTrue();
    }

    [Fact]
    public async Task A_live_session_whose_pool_is_at_its_hash_is_not_closed_and_its_stamp_does_not_move()
    {
        await using var rig = new Rig();
        var dial = rig.Open("garage", tokenHash: "hash-a");
        await dial.HelloAsync().WaitAsync(HangGuard);
        var replica = await rig.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);
        var stampBefore = rig.Sessions.CloseStamp("garage");

        await rig.Sessions.CloseRevokedAsync(Hashes(("garage", "hash-a")), CancellationToken.None).WaitAsync(HangGuard);

        AssertSessionStillOpen(rig, dial, replica, stampBefore);
    }

    [Fact]
    public async Task A_session_of_the_pool_default_is_closed_by_a_map_without_it_like_any_pool()
    {
        await using var rig = new Rig();
        var dial = rig.Open("default", tokenHash: "hash-a");
        await dial.HelloAsync().WaitAsync(HangGuard);
        var replica = await rig.Directory.WaitForLocalAsync("default", CancellationToken.None).WaitAsync(HangGuard);

        await rig.Sessions.CloseRevokedAsync(Hashes(), CancellationToken.None).WaitAsync(HangGuard);
        await dial.Accept.WaitAsync(HangGuard);

        dial.ShutdownReasons.Should().Equal("the pool was deleted");
        rig.Sessions.TryTakeCloseReason(replica.ReplicaId, out var reason).Should().BeTrue();
        reason.Should().Be("the pool was deleted");
    }

    [Fact]
    public async Task A_superseded_pass_closes_nothing()
    {
        await using var rig = new Rig();
        var dial = rig.Open("garage", tokenHash: "hash-a");
        await dial.HelloAsync().WaitAsync(HangGuard);
        var replica = await rig.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);
        var stampBefore = rig.Sessions.CloseStamp("garage");
        using var superseded = new CancellationTokenSource();
        await superseded.CancelAsync();

        await rig.Sessions.CloseRevokedAsync(Hashes(("garage", "hash-b")), superseded.Token).WaitAsync(HangGuard);

        AssertSessionStillOpen(rig, dial, replica, stampBefore);
    }

    [Fact]
    public async Task A_slot_in_its_grace_is_left_as_it_is()
    {
        await using var rig = new Rig();
        var dial = rig.Open("garage", tokenHash: "hash-a");
        await dial.HelloAsync().WaitAsync(HangGuard);
        var replica = await rig.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);
        await dial.ClosePeerAsync();
        await dial.Accept.WaitAsync(HangGuard);
        await rig.Time.WaitForTimerAsync(rig.Sessions.Grace);
        var stampBefore = rig.Sessions.CloseStamp("garage");

        await rig.Sessions.CloseRevokedAsync(Hashes(("garage", "hash-b")), CancellationToken.None).WaitAsync(HangGuard);

        dial.ShutdownReasons.Should().BeEmpty();
        rig.Sessions.TryTakeCloseReason(replica.ReplicaId, out _).Should().BeFalse();
        rig.Sessions.CloseStamp("garage").Should().Be(stampBefore);
        rig.Sessions.IsInGrace("garage").Should().BeTrue();
    }

    [Fact]
    public async Task A_dial_admitted_with_a_hash_that_is_now_another_is_closed_and_never_published()
    {
        await using var rig = new Rig();
        var dial = rig.Open("garage", tokenHash: "hash-a", currentTokenHash: Answers("hash-b"));

        var ack = await dial.HelloAsync().WaitAsync(HangGuard);
        await dial.Accept.WaitAsync(HangGuard);

        ack.Accepted.Should().BeTrue("the hello was admitted before the row was read again");
        rig.Directory.Published.Should().BeEmpty();
        dial.ShutdownReasons.Should().BeEmpty("the pool is sent no shutdown once its handshake was accepted");
        IsClosedLog(rig.Logs, "its token was rotated").Should().BeTrue();
        rig.Restarts("garage").Should().Be(0);
        (await rig.ConnectAsync("garage")).Ack.Accepted.Should().BeTrue("the slot of the closed dial is free");
    }

    [Fact]
    public async Task A_dial_admitted_with_a_hash_whose_row_is_gone_is_closed_as_deleted_and_never_published()
    {
        await using var rig = new Rig();
        var dial = rig.Open("garage", tokenHash: "hash-a", currentTokenHash: Answers(null));

        await dial.HelloAsync().WaitAsync(HangGuard);
        await dial.Accept.WaitAsync(HangGuard);

        rig.Directory.Published.Should().BeEmpty();
        dial.ShutdownReasons.Should().BeEmpty();
        IsClosedLog(rig.Logs, "the pool was deleted").Should().BeTrue();
    }

    [Fact]
    public async Task A_dial_admitted_with_the_hash_that_is_still_current_is_published()
    {
        await using var rig = new Rig();
        var dial = rig.Open("garage", tokenHash: "hash-a", currentTokenHash: Answers("hash-a"));

        await dial.HelloAsync().WaitAsync(HangGuard);
        var replica = await rig.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);

        replica.PoolId.Should().Be("garage");
        rig.Logs.Entries.Should().NotContain(entry => entry.Message.Contains("is closed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_dial_of_the_pool_default_reads_its_row_like_any_pool()
    {
        await using var rig = new Rig();
        var reads = 0;
        var dial = rig.Open("default", tokenHash: "hash-a", currentTokenHash: _ =>
        {
            Interlocked.Increment(ref reads);
            return Task.FromResult<string?>("hash-a");
        });

        await dial.HelloAsync().WaitAsync(HangGuard);
        await rig.Directory.WaitForLocalAsync("default", CancellationToken.None).WaitAsync(HangGuard);

        reads.Should().Be(1);
    }

    [Fact]
    public async Task A_second_read_that_throws_closes_the_dial_frees_the_slot_and_does_not_escape()
    {
        await using var rig = new Rig();
        var dial = rig.Open("garage", tokenHash: "hash-a", currentTokenHash: _ => throw new InvalidOperationException("the database is away"));

        await dial.HelloAsync().WaitAsync(HangGuard);
        var failure = await Record.ExceptionAsync(() => dial.Accept.WaitAsync(HangGuard));

        failure.Should().BeNull();
        rig.Directory.Published.Should().BeEmpty();
        rig.Logs.Entries.Where(entry => entry.Level == LogLevel.Error).Should().ContainSingle()
            .Which.Message.Should().Be("Pool garage is closed before it went live: its token could not be read again.");
        (await rig.ConnectAsync("garage")).Ack.Accepted.Should().BeTrue("the slot of the failed read is free");
    }

    [Fact]
    public async Task A_revocation_that_runs_after_the_second_read_and_before_the_session_is_live_closes_the_dial_and_never_publishes_it()
    {
        await using var rig = new Rig();
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dial = rig.Open("garage", tokenHash: "hash-a", currentTokenHash: async _ =>
        {
            answered.TrySetResult();
            await release.Task;
            return "hash-a";
        });

        var ack = dial.HelloAsync();
        await answered.Task.WaitAsync(HangGuard);
        await rig.Sessions.CloseRevokedAsync(Hashes(("garage", "hash-b")), CancellationToken.None).WaitAsync(HangGuard);
        release.SetResult();
        await dial.Accept.WaitAsync(HangGuard);
        await ack.WaitAsync(HangGuard);

        rig.Directory.Published.Should().BeEmpty();
        dial.ShutdownReasons.Should().BeEmpty();
        IsClosedLog(rig.Logs, "its token was rotated").Should().BeTrue();
        rig.Restarts("garage").Should().Be(0);
        (await rig.ConnectAsync("garage")).Ack.Accepted.Should().BeTrue("the slot of the closed dial is free");
    }

    private sealed class Dial
    {
        private readonly DuplexStreams streams;
        private PoolSession? session;
        private readonly CancellationTokenSource peerStop = new();
        private Task<PoolSessionEnd>? run;

        internal Dial(DuplexStreams streams, Task accept, Func<Task<PoolHelloAck>> hello, bool answersShutdown)
        {
            this.streams = streams;
            Accept = accept;
            Hello = hello;
            AnswersShutdown = answersShutdown;
        }

        internal Task Accept { get; }

        internal Func<Task<PoolHelloAck>> Hello { get; }

        internal bool AnswersShutdown { get; }

        internal PoolHelloAck Ack { get; set; } = null!;

        internal TaskCompletionSource ShutdownSeen { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Task ShutdownRequested => ShutdownSeen.Task;

        internal ConcurrentQueue<string?> ShutdownReasons { get; } = new();

        internal const string ParkTarget = "test.park";

        private readonly SemaphoreSlim parkReleases = new(0);
        private readonly object parkGate = new();
        private readonly List<(int Count, TaskCompletionSource Signal)> parkWaiters = [];
        private int parked;

        internal int ParkedAtShutdown { get; private set; } = -1;

        private volatile TaskCompletionSource shutdownAnswer = AnsweredAtOnce();

        internal void HoldShutdownAnswer() =>
            shutdownAnswer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void AnswerShutdown() => shutdownAnswer.TrySetResult();

        private static TaskCompletionSource AnsweredAtOnce()
        {
            var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            answered.SetResult();
            return answered;
        }

        internal void ReleaseParked(int count) => parkReleases.Release(count);

        internal Task WaitForParkedAsync(int count)
        {
            lock (parkGate)
            {
                if (parked >= count)
                {
                    return Task.CompletedTask;
                }

                var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                parkWaiters.Add((count, signal));
                return signal.Task;
            }
        }

        internal Task<PoolHelloAck> HelloAsync() => Hello();

        internal void StartPeer()
        {
            session = new PoolSession(streams.BInput, streams.BOutput, new PoolSessionOptions(), new FakeTimeProvider(), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            session.Handle(
                PoolTargets.Shutdown,
                PoolProtocolJson.Default.PoolShutdown,
                PoolProtocolJson.Default.PoolEmpty,
                async (request, _, cancellationToken) =>
                {
                    lock (parkGate)
                    {
                        ParkedAtShutdown = parked;
                    }

                    ShutdownReasons.Enqueue(request.Reason);
                    ShutdownSeen.TrySetResult();
                    await shutdownAnswer.Task.WaitAsync(cancellationToken);
                    if (!AnswersShutdown)
                    {
                        await Task.Delay(Timeout.Infinite, cancellationToken);
                    }

                    return new PoolEmpty();
                });
            session.Handle(
                ParkTarget,
                PoolProtocolJson.Default.PoolEmpty,
                PoolProtocolJson.Default.PoolEmpty,
                async (_, _, cancellationToken) =>
                {
                    EnterPark();
                    try
                    {
                        await parkReleases.WaitAsync(cancellationToken);
                    }
                    finally
                    {
                        LeavePark();
                    }

                    return new PoolEmpty();
                });
            run = session.RunAsync(peerStop.Token);
        }

        private void EnterPark()
        {
            lock (parkGate)
            {
                parked++;
                foreach (var waiter in parkWaiters.Where(waiter => parked >= waiter.Count).ToList())
                {
                    parkWaiters.Remove(waiter);
                    waiter.Signal.TrySetResult();
                }
            }
        }

        private void LeavePark()
        {
            lock (parkGate)
            {
                parked--;
            }
        }

        internal async Task ClosePeerAsync() => await streams.BOutput.DisposeAsync();

        internal async Task DisposeAsync()
        {
            await streams.BOutput.DisposeAsync();
            await peerStop.CancelAsync();
            if (session is not null)
            {
                try
                {
                    await run!.WaitAsync(HangGuard);
                }
                catch (Exception exception) when (exception is not TimeoutException)
                {
                }

                await session.DisposeAsync();
            }

            await streams.DisposeAsync();
        }
    }

    private sealed class Rig : IAsyncDisposable
    {
        private readonly ILoggerFactory loggerFactory;
        private readonly List<Dial> dials = [];
        private readonly Dictionary<string, long> restarts = [];
        private readonly MeterListener listener = new();
        private readonly object gate = new();

        internal Rig(int heartbeatSeconds = PoolLiveness.DefaultHeartbeatSeconds, FakeSlots? slots = null, string backend = TestHostSlots.Backend)
        {
            Slots = slots ?? new FakeSlots(Time);
            var pools = new PluginPoolsOptions { HeartbeatSeconds = heartbeatSeconds };
            loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(Logs).SetMinimumLevel(LogLevel.Trace));
            Directory = new PoolReplicaDirectory(loggerFactory.CreateLogger<PoolReplicaDirectory>(), Time);
            Metrics = new PoolMetrics();
            Sessions = new ExternalPoolSessions(
                new PoolSessionHost(Directory, [], Time, loggerFactory),
                Directory,
                Metrics,
                Lifetime,
                Time,
                loggerFactory.CreateLogger<ExternalPoolSessions>(),
                Options.Create(pools),
                TestHostSlots.Over(Slots, Time, pools, loggerFactory, backend: backend));
            listener.InstrumentPublished = (instrument, subscription) =>
            {
                if (ReferenceEquals(instrument.Meter.Scope, Metrics))
                {
                    subscription.EnableMeasurementEvents(instrument);
                }
            };
            listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                foreach (var tag in tags)
                {
                    if (tag.Key == "pool_id" && tag.Value is string poolId)
                    {
                        lock (gate)
                        {
                            restarts[poolId] = restarts.GetValueOrDefault(poolId) + value;
                        }
                    }
                }
            });
            listener.Start();
            Sessions.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
        }

        internal ObservedTimeProvider Time { get; } = new();

        internal FakeSlots Slots { get; }

        internal TestHostApplicationLifetime Lifetime { get; } = new();

        internal RecordingLoggerProvider Logs { get; } = new();

        internal PoolReplicaDirectory Directory { get; }

        internal PoolMetrics Metrics { get; }

        internal ExternalPoolSessions Sessions { get; }

        internal long Restarts(string poolId)
        {
            lock (gate)
            {
                return restarts.GetValueOrDefault(poolId);
            }
        }

        internal Task WhenHostSlotReleasedAsync(string poolId, PoolReplica replica) =>
            Slots.ReleasedAsync(PoolHostSlots.Key(poolId), PoolHostSlots.IdOf(TestHostSlots.Backend, replica.ReplicaId.Value)).WaitAsync(HangGuard);

        internal static Task WhenCancelled(CancellationToken token)
        {
            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            token.Register(() => signal.TrySetResult());
            return signal.Task;
        }

        internal Dial Open(string route, string? helloPoolId = null, Guid? replicaId = null, string? build = null, bool answersShutdown = true, bool unwritable = false, Func<Task>? handshakeAccepted = null, long? closeStamp = null, BlockedWriteStream? blockedWrite = null, string? tokenHash = null, Func<CancellationToken, Task<string?>>? currentTokenHash = null, CancellationToken aborted = default)
        {
            var streams = new DuplexStreams();
            Stream server = new DuplexStream(streams.AInput, blockedWrite ?? (unwritable ? new UnwritableStream() : streams.AOutput));
            var accept = Sessions.AcceptAsync(route, tokenHash ?? TestPoolTokenHashes.Hash, closeStamp ?? Sessions.CloseStamp(route), server, aborted, currentTokenHash ?? (tokenHash is null ? TestPoolTokenHashes.Current : Answers(tokenHash)), handshakeAccepted);
            _ = CloseServerSideWhenDoneAsync(accept, streams);
            var hello = new PoolHello(build ?? PoolBuild.Current, helloPoolId ?? route, replicaId ?? Guid.NewGuid(), 4242);
            Dial? dial = null;
            dial = new Dial(
                streams,
                accept,
                async () =>
                {
                    var ack = await PoolHandshake.SendHelloAsync(streams.BInput, streams.BOutput, hello, new FakeTimeProvider(), CancellationToken.None);
                    dial!.Ack = ack;
                    if (ack.Accepted)
                    {
                        dial.StartPeer();
                    }

                    return ack;
                },
                answersShutdown);
            dials.Add(dial);
            return dial;
        }

        private static async Task CloseServerSideWhenDoneAsync(Task accept, DuplexStreams streams)
        {
            try
            {
                await accept;
            }
            catch (Exception)
            {
            }

            await streams.AOutput.DisposeAsync();
        }

        internal async Task<Dial> ConnectAsync(string route, string? helloPoolId = null, Guid? replicaId = null, string? build = null, bool answersShutdown = true)
        {
            var dial = Open(route, helloPoolId, replicaId, build, answersShutdown);
            await dial.HelloAsync().WaitAsync(HangGuard);
            return dial;
        }

        public async ValueTask DisposeAsync()
        {
            await Lifetime.SignalStoppingAsync();
            await Sessions.StopAsync(CancellationToken.None).WaitAsync(HangGuard);
            foreach (var dial in dials)
            {
                await dial.DisposeAsync();
            }

            listener.Dispose();
            Sessions.Dispose();
            Metrics.Dispose();
            loggerFactory.Dispose();
        }
    }
}
