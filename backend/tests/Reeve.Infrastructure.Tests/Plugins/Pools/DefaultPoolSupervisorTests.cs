using System.Diagnostics.Metrics;
using System.Text.Json;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Frames;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class DefaultPoolSupervisorTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task With_no_launch_the_supervisor_asks_the_launcher_for_nothing_publishes_nothing_and_counts_no_restart()
    {
        await using var rig = new SupervisorRig(DefaultPoolLaunch.None);
        var restarts = new List<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, subscribed) =>
        {
            if (instrument.Name == "reeve_pool_restarts_total" && ReferenceEquals(instrument.Meter.Scope, rig.Metrics))
            {
                subscribed.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == "pool_id")
                {
                    lock (restarts)
                    {
                        restarts.Add(tag.Value as string ?? string.Empty);
                    }
                }
            }
        });
        listener.Start();

        await rig.StartAsync();
        await rig.Supervisor.ExecuteTask!.WaitAsync(HangGuard);

        rig.Launcher.Requests.Should().BeEmpty();
        rig.Replicas.Published.Should().BeEmpty();
        rig.Replicas.TryGetLocal(PoolIds.Default).Should().BeNull();
        lock (restarts)
        {
            restarts.Should().BeEmpty();
            rig.Metrics.Restarted("probe");
            restarts.Should().Equal("probe");
        }
    }

    [Fact]
    public async Task With_no_launch_the_default_pool_stays_unretired_and_a_wait_completes_when_a_pool_connects()
    {
        await using var rig = new SupervisorRig(DefaultPoolLaunch.None);
        await rig.StartAsync();
        await rig.Supervisor.ExecuteTask!.WaitAsync(HangGuard);
        var waiting = rig.Replicas.WaitForLocalAsync(PoolIds.Default, CancellationToken.None);
        var replica = new PoolReplica(PoolIds.Default, PoolReplicaId.New(), Environment.ProcessId, Substitute.For<IPoolCaller>(), CancellationToken.None);

        waiting.IsCompleted.Should().BeFalse("a retired pool would have answered with a cancellation");
        using var publication = rig.Replicas.Publish(replica, _ => { }, CancellationToken.None);

        (await waiting.WaitAsync(HangGuard)).Should().BeSameAs(replica);
    }

    [Fact]
    public async Task The_replica_is_published_after_the_handshake()
    {
        await using var rig = new SupervisorRig();
        await rig.StartAsync();

        var (process, pool, replica) = await rig.PublishAsync(1);
        var ping = await replica.Caller.CallAsync(PoolTargets.Ping, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolPingResponse, new PoolCallOptions(), CancellationToken.None);

        pool.Ack.Accepted.Should().BeTrue();
        replica.PoolId.Should().Be("default");
        replica.ReplicaId.Should().Be(process.Request.ReplicaId);
        replica.ProcessId.Should().Be(process.ProcessId);
        rig.Replicas.TryGetLocal("default").Should().BeSameAs(replica);
        ping.ProcessId.Should().Be(4242);
        process.Request.HostAssemblyPath.Should().Be(Path.GetFullPath("Reeve.PluginHost.dll"));
    }

    [Fact]
    public async Task A_waiter_started_before_the_handshake_completes_with_the_published_replica()
    {
        await using var rig = new SupervisorRig();
        await rig.StartAsync();
        var first = rig.Replicas.WaitForLocalAsync("default", CancellationToken.None);
        var second = rig.Replicas.WaitForLocalAsync("default", CancellationToken.None);

        var (_, pool, replica) = await rig.PublishAsync(1);

        (await first.WaitAsync(HangGuard)).Should().BeSameAs(replica);
        (await second.WaitAsync(HangGuard)).Should().BeSameAs(replica);
    }

    [Fact]
    public async Task Cancelling_one_waiter_leaves_the_others_waiting()
    {
        await using var rig = new SupervisorRig();
        await rig.StartAsync();
        using var cancellation = new CancellationTokenSource();
        var cancelled = rig.Replicas.WaitForLocalAsync("default", cancellation.Token);
        var waiting = rig.Replicas.WaitForLocalAsync("default", CancellationToken.None);

        await cancellation.CancelAsync();
        await cancelled.Invoking(task => task).Should().ThrowAsync<OperationCanceledException>();
        var (_, pool, replica) = await rig.PublishAsync(1);

        (await waiting.WaitAsync(HangGuard)).Should().BeSameAs(replica);
    }

    [Fact]
    public async Task A_hello_for_another_replica_is_refused_and_the_process_killed()
    {
        await using var rig = new SupervisorRig();
        await rig.StartAsync();
        var process = await rig.Launcher.LaunchNumberAsync(1);

        var pool = await rig.ConnectAsync(process, replicaId: Guid.NewGuid());
        await process.Killed.WaitAsync(HangGuard);

        pool.Ack.Accepted.Should().BeFalse();
        pool.Ack.Refusal.Should().Be("replica_unexpected");
        rig.Replicas.TryGetLocal("default").Should().BeNull();
    }

    [Fact]
    public async Task A_hello_for_another_pool_is_refused_and_the_process_killed()
    {
        await using var rig = new SupervisorRig();
        await rig.StartAsync();
        var process = await rig.Launcher.LaunchNumberAsync(1);

        var pool = await rig.ConnectAsync(process, poolId: "other");
        await process.Killed.WaitAsync(HangGuard);

        pool.Ack.Refusal.Should().Be("replica_unexpected");
    }

    [Fact]
    public async Task A_host_that_never_says_hello_is_killed_after_the_start_timeout()
    {
        await using var rig = new SupervisorRig();
        await rig.StartAsync();
        var process = await rig.Launcher.LaunchNumberAsync(1);
        await rig.Time.WaitForTimerAsync(TimeSpan.FromSeconds(30));

        rig.Time.Advance(TimeSpan.FromSeconds(30));
        await process.Killed.WaitAsync(HangGuard);

        rig.Replicas.TryGetLocal("default").Should().BeNull();
    }

    [Fact]
    public async Task A_process_that_exits_before_the_handshake_counts_as_a_failed_start()
    {
        await using var rig = new SupervisorRig();
        await rig.StartAsync();
        var process = await rig.Launcher.LaunchNumberAsync(1);
        await rig.Time.WaitForTimerAsync(TimeSpan.FromSeconds(30));

        process.Exit(2);
        await rig.Time.WaitForTimerAsync(TimeSpan.FromSeconds(1));
        rig.Time.Advance(TimeSpan.FromSeconds(1));

        var second = await rig.Launcher.LaunchNumberAsync(2).WaitAsync(HangGuard);
        second.Request.ReplicaId.Should().NotBe(process.Request.ReplicaId);
        rig.Logs.Entries.Should().Contain(entry => entry.Message.Contains("exited with code 2") && entry.Message.Contains("default"));
    }

    [Fact]
    public async Task A_lost_session_unpublishes_the_replica_and_relaunches_after_the_delay()
    {
        await using var rig = new SupervisorRig();
        await rig.StartAsync();
        var (process, _, replica) = await rig.PublishAsync(1);
        var lost = new TaskCompletionSource();
        var publishedAtLoss = (PoolReplica?)replica;
        await using var registration = replica.Lost.Register(() =>
        {
            publishedAtLoss = rig.Replicas.TryGetLocal("default");
            lost.TrySetResult();
        });

        process.ClosePoolSide();
        await lost.Task.WaitAsync(HangGuard);
        await process.Killed.WaitAsync(HangGuard);
        await rig.Time.WaitForTimerAsync(TimeSpan.FromSeconds(1));
        rig.Time.Advance(TimeSpan.FromSeconds(1));
        var second = await rig.Launcher.LaunchNumberAsync(2).WaitAsync(HangGuard);

        publishedAtLoss.Should().BeNull();
        rig.Replicas.TryGetLocal("default").Should().BeNull();
        second.Request.ReplicaId.Should().NotBe(process.Request.ReplicaId);
    }

    [Fact]
    public async Task Find_answers_the_published_replica_and_null_after_it_is_lost()
    {
        await using var rig = new SupervisorRig();
        await rig.StartAsync();
        var (process, _, replica) = await rig.PublishAsync(1);
        var lost = new TaskCompletionSource();
        await using var registration = replica.Lost.Register(() => lost.TrySetResult());

        var published = rig.Replicas.Find(replica.ReplicaId);
        var stranger = rig.Replicas.Find(PoolReplicaId.New());
        process.ClosePoolSide();
        await lost.Task.WaitAsync(HangGuard);
        await process.Killed.WaitAsync(HangGuard);

        published.Should().BeSameAs(replica);
        stranger.Should().BeNull();
        rig.Replicas.Find(replica.ReplicaId).Should().BeNull();
    }

    [Fact]
    public async Task A_lost_session_kills_the_process_before_lost_is_cancelled()
    {
        await using var rig = new SupervisorRig();
        await rig.StartAsync();
        var (process, _, replica) = await rig.PublishAsync(1);
        var exitedAtLoss = false;
        var lost = new TaskCompletionSource();
        await using var registration = replica.Lost.Register(() =>
        {
            exitedAtLoss = process.Exited.IsCompleted;
            lost.TrySetResult();
        });

        process.ClosePoolSide();
        await lost.Task.WaitAsync(HangGuard);

        exitedAtLoss.Should().BeTrue();
        process.KillCount.Should().Be(1);
    }

    [Fact]
    public async Task A_process_that_does_not_exit_is_reported_and_lost_is_cancelled_after_the_exit_wait()
    {
        await using var rig = new SupervisorRig(options => options.HeartbeatSeconds = 30);
        await rig.StartAsync();
        var (process, _, replica) = await rig.PublishAsync(1);
        process.IgnoresKill = true;
        var exitWait = TimeSpan.FromSeconds(5);

        process.ClosePoolSide();
        await process.Killed.WaitAsync(HangGuard);
        await rig.Time.WaitForTimerAsync(exitWait, 1);
        rig.Time.Advance(exitWait - TimeSpan.FromMilliseconds(1));
        var lostBeforeTheWait = replica.Lost.IsCancellationRequested;
        rig.Time.Advance(TimeSpan.FromMilliseconds(1));
        await LostAsync(replica);

        lostBeforeTheWait.Should().BeFalse();
        rig.Logs.Entries.Where(entry => entry.Level == Microsoft.Extensions.Logging.LogLevel.Error && entry.Message.Contains("did not exit")).Should().ContainSingle();
    }

    [Fact]
    public async Task An_abandoned_replica_is_unpublished_killed_and_relaunched()
    {
        await using var rig = new SupervisorRig();
        await rig.StartAsync();
        var (process, _, replica) = await rig.PublishAsync(1);

        rig.Replicas.Abandon(replica.ReplicaId, "the lease check failed");
        var foundAfterAbandon = rig.Replicas.Find(replica.ReplicaId);
        await process.Killed.WaitAsync(HangGuard);
        await LostAsync(replica);
        await rig.Time.WaitForTimerAsync(TimeSpan.FromSeconds(1), 1);
        rig.Time.Advance(TimeSpan.FromSeconds(1));
        var second = await rig.Launcher.LaunchNumberAsync(2).WaitAsync(HangGuard);

        foundAfterAbandon.Should().BeNull();
        rig.Replicas.TryGetLocal("default").Should().BeNull();
        second.Request.ReplicaId.Should().NotBe(process.Request.ReplicaId);
        rig.Logs.Entries.Should().ContainSingle(entry =>
            entry.Level == Microsoft.Extensions.Logging.LogLevel.Error
            && entry.Message.Contains("is abandoned: the lease check failed"));
    }

    [Fact]
    public async Task An_abandoned_replica_ends_its_session_at_once_and_is_lost_after_the_exit_wait()
    {
        await using var rig = new SupervisorRig(options => options.HeartbeatSeconds = 30);
        await rig.StartAsync();
        var (process, _, replica) = await rig.PublishAsync(1);
        process.IgnoresKill = true;
        var exitWait = TimeSpan.FromSeconds(5);

        rig.Replicas.Abandon(replica.ReplicaId, "the lease check failed");
        var call = replica.Caller.CallAsync(
            FakePool.ParkTarget,
            new PoolEmpty(),
            PoolProtocolJson.Default.PoolEmpty,
            PoolProtocolJson.Default.PoolEmpty,
            new PoolCallOptions(),
            CancellationToken.None);
        var failure = await call.Invoking(task => task.WaitAsync(HangGuard)).Should().ThrowAsync<PoolCallException>();
        await process.Killed.WaitAsync(HangGuard);
        await rig.Time.WaitForTimerAsync(exitWait, 1);
        var lostBeforeTheWait = replica.Lost.IsCancellationRequested;
        rig.Time.Advance(exitWait - TimeSpan.FromMilliseconds(1));
        var lostJustBefore = replica.Lost.IsCancellationRequested;
        rig.Time.Advance(TimeSpan.FromMilliseconds(1));
        await LostAsync(replica);

        failure.Which.Code.Should().Be(PoolCallCodes.SessionEnded);
        lostBeforeTheWait.Should().BeFalse();
        lostJustBefore.Should().BeFalse();
    }

    [Fact]
    public async Task A_replica_whose_session_ended_is_no_longer_found_once_a_pending_call_has_failed()
    {
        await using var rig = new SupervisorRig(options => options.HeartbeatSeconds = 30);
        var livenessTimeout = TimeSpan.FromSeconds(90);
        using var hold = rig.Time.HoldTimerDisposal(livenessTimeout);
        await rig.StartAsync();
        var (process, pool, replica) = await rig.PublishAsync(1);
        var call = replica.Caller.CallAsync(
            FakePool.ParkTarget,
            new PoolEmpty(),
            PoolProtocolJson.Default.PoolEmpty,
            PoolProtocolJson.Default.PoolEmpty,
            new PoolCallOptions(),
            CancellationToken.None);
        await pool.WaitForParkedAsync(1).WaitAsync(HangGuard);
        var calls = new PoolCalls(() => rig.Replicas, TestPoolLaunches.Child());

        process.ClosePoolSide();
        var failure = await call.Invoking(task => task.WaitAsync(HangGuard)).Should().ThrowAsync<PoolCallException>();
        var found = rig.Replicas.Find(replica.ReplicaId);
        var local = rig.Replicas.TryGetLocal(PoolIds.Default);
        var published = calls.IsPublished(replica.ReplicaId);
        var lostYet = replica.Lost.IsCancellationRequested;

        failure.Which.Code.Should().Be(PoolCallCodes.SessionEnded);
        found.Should().BeNull();
        published.Should().BeFalse();
        local.Should().BeNull();
        lostYet.Should().BeFalse();
        hold.Dispose();
        await LostAsync(replica);
    }

    [Fact]
    public async Task Abandoning_a_replica_whose_session_ended_does_nothing()
    {
        await using var rig = new SupervisorRig(options => options.HeartbeatSeconds = 30);
        var livenessTimeout = TimeSpan.FromSeconds(90);
        using var hold = rig.Time.HoldTimerDisposal(livenessTimeout);
        await rig.StartAsync();
        var (process, pool, replica) = await rig.PublishAsync(1);
        var call = replica.Caller.CallAsync(
            FakePool.ParkTarget,
            new PoolEmpty(),
            PoolProtocolJson.Default.PoolEmpty,
            PoolProtocolJson.Default.PoolEmpty,
            new PoolCallOptions(),
            CancellationToken.None);
        await pool.WaitForParkedAsync(1).WaitAsync(HangGuard);
        process.ClosePoolSide();
        await call.Invoking(task => task.WaitAsync(HangGuard)).Should().ThrowAsync<PoolCallException>();

        rig.Replicas.Abandon(replica.ReplicaId, "the lease check failed");
        var lostYet = replica.Lost.IsCancellationRequested;

        lostYet.Should().BeFalse();
        rig.Logs.Entries.Should().NotContain(entry => entry.Message.Contains("is abandoned"));
        hold.Dispose();
        await LostAsync(replica);
    }

    [Fact]
    public async Task Abandoning_a_replica_twice_does_nothing_the_second_time()
    {
        await using var rig = new SupervisorRig();
        await rig.StartAsync();
        var (process, _, replica) = await rig.PublishAsync(1);

        rig.Replicas.Abandon(replica.ReplicaId, "the first reason");
        rig.Replicas.Abandon(replica.ReplicaId, "the second reason");
        await LostAsync(replica);

        process.KillCount.Should().Be(1);
        rig.Logs.Entries.Should().ContainSingle(entry => entry.Message.Contains("is abandoned"));
    }

    [Fact]
    public async Task Abandoning_while_the_host_is_stopping_does_nothing()
    {
        await using var rig = new SupervisorRig();
        await rig.StartAsync();
        var process = await rig.Launcher.LaunchNumberAsync(1);
        PoolReplica? replica = null;
        await rig.ConnectAsync(process, onShutdown: () => rig.Replicas.Abandon(replica!.ReplicaId, "too late"));
        replica = await rig.Replicas.WaitForLocalAsync("default", CancellationToken.None);

        await rig.StopAsync();

        process.KillCount.Should().Be(0);
        (await process.Exited).Should().Be(0);
        rig.Logs.Entries.Should().NotContain(entry => entry.Message.Contains("is abandoned"));
    }

    [Fact]
    public async Task Abandoning_a_replica_that_is_not_published_does_nothing()
    {
        await using var rig = new SupervisorRig();
        await rig.StartAsync();
        var (process, _, replica) = await rig.PublishAsync(1);

        rig.Replicas.Abandon(PoolReplicaId.New(), "not this one");

        rig.Replicas.Find(replica.ReplicaId).Should().BeSameAs(replica);
        process.KillCount.Should().Be(0);
        replica.Lost.IsCancellationRequested.Should().BeFalse();
        rig.Logs.Entries.Should().NotContain(entry => entry.Message.Contains("is abandoned"));
    }

    [Fact]
    public async Task Find_answers_null_while_the_process_of_an_unpublished_replica_is_still_exiting()
    {
        await using var rig = new SupervisorRig(options => options.HeartbeatSeconds = 30);
        await rig.StartAsync();
        var (process, _, replica) = await rig.PublishAsync(1);
        process.IgnoresKill = true;
        var exitWait = DefaultPoolSupervisor.ExitWait;

        process.ClosePoolSide();
        await process.Killed.WaitAsync(HangGuard);
        await rig.Time.WaitForTimerAsync(exitWait, 1);

        rig.Replicas.Find(replica.ReplicaId).Should().BeNull();
        rig.Replicas.TryGetLocal("default").Should().BeNull();
        replica.Lost.IsCancellationRequested.Should().BeFalse();
        rig.Time.Advance(exitWait);
        await LostAsync(replica);
    }

    [Fact]
    public async Task Consecutive_failures_double_the_delay_up_to_the_maximum()
    {
        await using var rig = new SupervisorRig(options => options.StartTimeout = TimeSpan.FromSeconds(45));
        rig.Launcher.OnLaunched = process => process.ClosePoolSide();
        await rig.StartAsync();
        var delays = new[] { 1, 2, 4, 8, 16, 30, 30 };

        for (var attempt = 0; attempt < delays.Length; attempt++)
        {
            var delay = TimeSpan.FromSeconds(delays[attempt]);
            var occurrence = delays[..(attempt + 1)].Count(seconds => seconds == delays[attempt]);
            await rig.Time.WaitForTimerAsync(delay, occurrence);

            rig.Time.Advance(delay - TimeSpan.FromMilliseconds(1));
            rig.Launcher.Requests.Should().HaveCount(attempt + 1);
            rig.Time.Advance(TimeSpan.FromMilliseconds(1));
            await rig.Launcher.LaunchNumberAsync(attempt + 2).WaitAsync(HangGuard);
        }

        rig.Launcher.Requests.Should().HaveCount(delays.Length + 1);
    }

    [Fact]
    public async Task A_session_that_stayed_up_resets_the_delay()
    {
        await using var rig = new SupervisorRig(options => options.HeartbeatSeconds = 30);
        rig.Launcher.OnLaunched = process =>
        {
            if (rig.Launcher.Requests.Count < 3)
            {
                process.ClosePoolSide();
            }
        };
        await rig.StartAsync();
        await rig.Time.WaitForTimerAsync(TimeSpan.FromSeconds(1), 1);
        rig.Time.Advance(TimeSpan.FromSeconds(1));
        await rig.Time.WaitForTimerAsync(TimeSpan.FromSeconds(2), 1);
        rig.Time.Advance(TimeSpan.FromSeconds(2));
        var (process, _, _) = await rig.PublishAsync(3);

        rig.Time.Advance(TimeSpan.FromSeconds(60));
        process.ClosePoolSide();
        await rig.Time.WaitForTimerAsync(TimeSpan.FromSeconds(1), 2);
        rig.Time.Advance(TimeSpan.FromSeconds(1));

        await rig.Launcher.LaunchNumberAsync(4).WaitAsync(HangGuard);
    }

    [Fact]
    public async Task The_supervisor_sends_a_heartbeat_every_configured_interval()
    {
        await using var rig = new SupervisorRig(options => options.HeartbeatSeconds = 2);
        await rig.StartAsync();
        var process = await rig.Launcher.LaunchNumberAsync(1);
        var pool = await SilentPool.ConnectAsync(process);
        var replica = await rig.Replicas.WaitForLocalAsync("default", CancellationToken.None);
        await rig.Time.WaitForTimerAsync(TimeSpan.FromSeconds(2));

        rig.Time.Advance(TimeSpan.FromSeconds(2));
        var frame = await pool.ReadFrameAsync().WaitAsync(HangGuard);

        frame.Kind.Should().Be(PoolFrameKind.Heartbeat);
        pool.Leave();
        await LostAsync(replica);
    }

    [Fact]
    public async Task A_replica_that_stays_silent_for_three_heartbeat_intervals_is_lost()
    {
        await using var rig = new SupervisorRig(options => options.HeartbeatSeconds = 2);
        await rig.StartAsync();
        var process = await rig.Launcher.LaunchNumberAsync(1);
        _ = await SilentPool.ConnectAsync(process);
        var replica = await rig.Replicas.WaitForLocalAsync("default", CancellationToken.None);
        await rig.Time.WaitForTimerAsync(TimeSpan.FromSeconds(6));

        rig.Time.Advance(TimeSpan.FromSeconds(5));
        var stillPublished = rig.Replicas.TryGetLocal("default");
        var lostBeforeSix = replica.Lost.IsCancellationRequested;
        rig.Time.Advance(TimeSpan.FromSeconds(1));
        await LostAsync(replica);

        stillPublished.Should().BeSameAs(replica);
        lostBeforeSix.Should().BeFalse();
        rig.Replicas.TryGetLocal("default").Should().BeNull();
    }

    [Fact]
    public async Task A_process_whose_kill_throws_still_loses_its_replica_and_is_relaunched()
    {
        await using var rig = new SupervisorRig(options => options.HeartbeatSeconds = 30);
        rig.Launcher.OnLaunched = process =>
        {
            if (rig.Launcher.Requests.Count < 3)
            {
                process.ClosePoolSide();
            }
            else
            {
                process.KillFailure = new InvalidOperationException("The process cannot be killed.");
            }
        };
        await rig.StartAsync();
        await rig.Time.WaitForTimerAsync(TimeSpan.FromSeconds(1), 1);
        rig.Time.Advance(TimeSpan.FromSeconds(1));
        await rig.Time.WaitForTimerAsync(TimeSpan.FromSeconds(2), 1);
        rig.Time.Advance(TimeSpan.FromSeconds(2));
        var (process, _, replica) = await rig.PublishAsync(3);

        rig.Time.Advance(TimeSpan.FromSeconds(60));
        process.ClosePoolSide();
        await process.Killed.WaitAsync(HangGuard);
        await rig.Time.WaitForTimerAsync(DefaultPoolSupervisor.ExitWait, 1);
        rig.Time.Advance(DefaultPoolSupervisor.ExitWait);
        await LostAsync(replica);
        await rig.Time.WaitForTimerAsync(TimeSpan.FromSeconds(1), 2);
        rig.Time.Advance(TimeSpan.FromSeconds(1));
        await rig.Launcher.LaunchNumberAsync(4).WaitAsync(HangGuard);
        await process.Disposed.WaitAsync(HangGuard);

        rig.Replicas.TryGetLocal("default").Should().BeNull();
        process.KillCount.Should().Be(1);
    }

    [Fact]
    public async Task A_failure_right_after_publishing_still_unpublishes_and_cancels_lost()
    {
        await using var rig = new SupervisorRig();
        var failures = 0;
        rig.Logs.ThrowWhen = message => message.Contains("is running as process", StringComparison.Ordinal) && Interlocked.Increment(ref failures) == 1;
        await rig.StartAsync();
        var waiting = rig.Replicas.WaitForLocalAsync("default", CancellationToken.None);
        var process = await rig.Launcher.LaunchNumberAsync(1);
        await rig.ConnectAsync(process);
        var replica = await waiting.WaitAsync(HangGuard);

        await LostAsync(replica);
        await rig.Time.WaitForTimerAsync(TimeSpan.FromSeconds(1), 1);
        rig.Replicas.TryGetLocal("default").Should().BeNull();
        rig.Time.Advance(TimeSpan.FromSeconds(1));
        await rig.Launcher.LaunchNumberAsync(2).WaitAsync(HangGuard);
    }

    [Fact]
    public async Task The_default_pool_logs_its_publication_and_the_end_of_its_session_in_the_words_it_always_used()
    {
        await using var rig = new SupervisorRig();
        await rig.StartAsync();
        var (process, _, replica) = await rig.PublishAsync(1);

        process.ClosePoolSide();
        await LostAsync(replica);
        await rig.Time.WaitForTimerAsync(TimeSpan.FromSeconds(1), 1);

        rig.Logs.Entries.Should().ContainSingle(entry => entry.Level == Microsoft.Extensions.Logging.LogLevel.Information && entry.Message == $"Pool default replica {replica.ReplicaId.Value} is running as process {replica.ProcessId}.");
        rig.Logs.Entries.Should().ContainSingle(entry => entry.Level == Microsoft.Extensions.Logging.LogLevel.Warning && entry.Message == "Pool default ended its session with PeerClosed.");
    }

    [Fact]
    public async Task A_session_that_ended_before_it_was_stable_still_doubles_the_delay()
    {
        await using var rig = new SupervisorRig();
        await rig.StartAsync();
        var (first, _, firstReplica) = await rig.PublishAsync(1);
        first.ClosePoolSide();
        await LostAsync(firstReplica);
        await rig.Time.WaitForTimerAsync(TimeSpan.FromSeconds(1), 1);
        rig.Time.Advance(TimeSpan.FromSeconds(1));
        var (second, _, secondReplica) = await rig.PublishAsync(2);

        second.ClosePoolSide();
        await LostAsync(secondReplica);
        await rig.Time.WaitForTimerAsync(TimeSpan.FromSeconds(2), 1);
        rig.Time.Advance(TimeSpan.FromSeconds(2) - TimeSpan.FromMilliseconds(1));
        var launchedEarly = rig.Launcher.Requests.Count;
        rig.Time.Advance(TimeSpan.FromMilliseconds(1));
        await rig.Launcher.LaunchNumberAsync(3).WaitAsync(HangGuard);

        launchedEarly.Should().Be(2);
    }

    [Fact]
    public async Task Stopping_cancels_the_replicas_lost_token_before_asking_the_pool_to_shut_down()
    {
        await using var rig = new SupervisorRig();
        await rig.StartAsync();
        var process = await rig.Launcher.LaunchNumberAsync(1);
        PoolReplica? replica = null;
        var lostAtRequest = false;
        PoolReplica? publishedAtRequest = null;
        await rig.ConnectAsync(process, onShutdown: () =>
        {
            lostAtRequest = replica!.Lost.IsCancellationRequested;
            publishedAtRequest = rig.Replicas.TryGetLocal("default");
        });
        replica = await rig.Replicas.WaitForLocalAsync("default", CancellationToken.None);

        await rig.StopAsync();

        lostAtRequest.Should().BeTrue();
        publishedAtRequest.Should().BeNull();
    }

    private static Task LostAsync(PoolReplica replica)
    {
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        replica.Lost.Register(() => lost.TrySetResult());
        return lost.Task.WaitAsync(HangGuard);
    }

    [Fact]
    public async Task Stopping_asks_the_pool_to_shut_down_and_launches_nothing_more()
    {
        await using var rig = new SupervisorRig();
        await rig.StartAsync();
        var (process, pool, _) = await rig.PublishAsync(1);

        await rig.StopAsync();

        pool.ShutdownRequested.IsCompleted.Should().BeTrue();
        process.Killed.IsCompleted.Should().BeFalse();
        (await process.Exited).Should().Be(0);
        rig.Launcher.Requests.Should().HaveCount(1);
        rig.Replicas.TryGetLocal("default").Should().BeNull();
    }

    [Fact]
    public async Task Stopping_kills_a_pool_that_ignores_shutdown()
    {
        await using var rig = new SupervisorRig();
        await rig.StartAsync();
        var process = await rig.Launcher.LaunchNumberAsync(1);
        var pool = await rig.ConnectAsync(process, answersShutdown: false);
        await rig.Replicas.WaitForLocalAsync("default", CancellationToken.None);

        var stopping = rig.StopAsync();
        await pool.ShutdownRequested.WaitAsync(HangGuard);
        await rig.AdvanceShutdownTimersUntilKilledAsync(process);
        await process.Killed.WaitAsync(HangGuard);
        await stopping.WaitAsync(HangGuard);

        rig.Launcher.Requests.Should().HaveCount(1);
    }

    [Fact]
    public async Task The_childs_output_lines_are_logged()
    {
        await using var rig = new SupervisorRig();
        await rig.StartAsync();
        var process = await rig.Launcher.LaunchNumberAsync(1);

        process.EmitOutput("the pool says something");

        rig.Logs.Entries.Should().Contain(entry =>
            entry.Level == Microsoft.Extensions.Logging.LogLevel.Information
            && entry.Message.Contains("the pool says something")
            && entry.Message.Contains("default"));
    }

    [Fact]
    public async Task A_line_break_inside_an_output_line_reaches_the_log_escaped()
    {
        await using var rig = new SupervisorRig();
        await rig.StartAsync();
        var process = await rig.Launcher.LaunchNumberAsync(1);

        process.EmitOutput("first\r\nforged\nsecond");

        var entry = rig.Logs.Entries.Single(candidate => candidate.Message.Contains("first"));
        entry.Level.Should().Be(Microsoft.Extensions.Logging.LogLevel.Information);
        entry.Message.Should().Contain("first\\r\\nforged\\nsecond").And.NotContain("\r").And.NotContain("\n");
    }

    [Fact]
    public async Task A_shutdown_request_is_sent_while_every_urgent_place_is_taken()
    {
        await using var rig = new SupervisorRig();
        await rig.StartAsync();
        var process = await rig.Launcher.LaunchNumberAsync(1);
        var parkedAtShutdown = -1;
        FakePool? pool = null;
        pool = await rig.ConnectAsync(process, onShutdown: () => parkedAtShutdown = pool!.Parked);
        var replica = await rig.Replicas.WaitForLocalAsync(PoolIds.Default, CancellationToken.None);
        var holding = Enumerable.Range(0, PoolCallLimits.MaxUrgentOutstanding)
            .Select(_ => replica.Caller.CallAsync(
                FakePool.ParkTarget,
                new PoolEmpty(),
                PoolProtocolJson.Default.PoolEmpty,
                PoolProtocolJson.Default.PoolEmpty,
                new PoolCallOptions(Class: PoolCallClass.Urgent),
                CancellationToken.None))
            .ToList();
        await pool.WaitForParkedAsync(PoolCallLimits.MaxUrgentOutstanding).WaitAsync(HangGuard);
        pool.HoldShutdownAnswer();

        var stopping = rig.StopAsync();
        await pool.ShutdownRequested.WaitAsync(HangGuard);
        parkedAtShutdown.Should().Be(PoolCallLimits.MaxUrgentOutstanding);
        pool.ReleaseParked(PoolCallLimits.MaxUrgentOutstanding);
        await Task.WhenAll(holding).WaitAsync(HangGuard);
        pool.AnswerShutdown();
        await stopping.WaitAsync(HangGuard);

        process.Killed.IsCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task A_launcher_that_throws_counts_as_a_failed_start_and_is_tried_again()
    {
        await using var rig = new SupervisorRig();
        var failing = true;
        rig.Launcher.Failure = _ => failing ? new InvalidOperationException("The .NET host is missing.") : null;
        await rig.StartAsync();

        await rig.Time.WaitForTimerAsync(TimeSpan.FromSeconds(1), 1);
        failing = false;
        rig.Time.Advance(TimeSpan.FromSeconds(1));
        var (_, pool, replica) = await rig.PublishAsync(2);

        replica.ProcessId.Should().Be(40002);
        rig.Launcher.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task Waiting_after_the_host_stopped_is_cancelled()
    {
        await using var rig = new SupervisorRig();
        await rig.StartAsync();
        await rig.StopAsync();

        await rig.Replicas.WaitForLocalAsync("default", CancellationToken.None)
            .Invoking(task => task)
            .Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Registered_endpoints_answer_a_call_from_the_pool()
    {
        var endpoints = new EchoEndpoints();
        await using var rig = new SupervisorRig(null, endpoints);
        await rig.StartAsync();

        var (_, pool, _) = await rig.PublishAsync(1);
        var answer = await pool.CallHostAsync("test.echo", JsonElement.Parse("{\"a\":7}")).WaitAsync(HangGuard);

        answer.GetProperty("a").GetInt32().Should().Be(7);
        endpoints.Registered.Should().ContainSingle().Which.Should().Be(rig.Launcher.Requests[0].ReplicaId);
    }

    [Fact]
    public async Task The_published_replica_calls_through_the_gate()
    {
        await using var rig = new SupervisorRig();
        await rig.StartAsync();

        var (_, _, replica) = await rig.PublishAsync(1);
        var ping = await replica.Caller.CallAsync(
            PoolTargets.Ping,
            new PoolEmpty(),
            PoolProtocolJson.Default.PoolEmpty,
            PoolProtocolJson.Default.PoolPingResponse,
            new PoolCallOptions(Lane: "x"),
            CancellationToken.None).WaitAsync(HangGuard);

        ping.ProcessId.Should().Be(4242);
    }

    [Fact]
    public async Task The_pool_is_not_relaunched_once_the_host_is_stopping()
    {
        await using var rig = new SupervisorRig();
        await rig.StartAsync();
        var (process, _, _) = await rig.PublishAsync(1);

        await rig.Lifetime.SignalStoppingAsync();
        process.ClosePoolSide();
        await process.Killed.WaitAsync(HangGuard);
        await rig.Supervisor.ExecuteTask!.WaitAsync(HangGuard);
        rig.Time.Advance(TimeSpan.FromMinutes(10));

        rig.Launcher.Requests.Should().HaveCount(1);
    }

    private sealed class EchoEndpoints : IPoolHostEndpoints
    {
        private readonly List<PoolReplicaId> registered = [];

        public IReadOnlyList<PoolReplicaId> Registered => registered;

        public void Register(PoolSession session, PoolReplicaId replicaId)
        {
            registered.Add(replicaId);
            session.Handle("test.echo", (_, payload, _) => Task.FromResult(payload));
        }
    }
}
