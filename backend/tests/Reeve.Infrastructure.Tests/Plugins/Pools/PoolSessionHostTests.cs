using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Protocol.Tests;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class PoolSessionHostTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task A_session_for_another_pool_id_is_published_under_that_id_and_unpublished_when_it_ends()
    {
        await using var rig = new Rig();
        var running = rig.Start("garage");

        var replica = await rig.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);
        rig.Directory.TryGetLocal("garage").Should().BeSameAs(replica);
        rig.Directory.TryGetLocal("default").Should().BeNull();
        replica.PoolId.Should().Be("garage");

        await rig.ClosePeerAsync();
        await rig.CopiesGoneCalled.WaitAsync(HangGuard);
        rig.Directory.TryGetLocal("garage").Should().BeNull();
        rig.ReleaseCopies.SetResult();
        var result = await running.WaitAsync(HangGuard);

        rig.Directory.TryGetLocal("garage").Should().BeNull();
        rig.Directory.TryGetLocal("default").Should().BeNull();
        result.AskedToStop.Should().BeFalse();
        result.End.Should().NotBeNull();
    }

    [Fact]
    public async Task Lost_is_cancelled_only_after_the_copies_are_gone()
    {
        await using var rig = new Rig();
        var running = rig.Start("garage");
        var replica = await rig.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);

        await rig.ClosePeerAsync();
        await rig.CopiesGoneCalled.WaitAsync(HangGuard);

        rig.Directory.TryGetLocal("garage").Should().BeNull();
        replica.Lost.IsCancellationRequested.Should().BeFalse("the copies are not yet gone");
        running.IsCompleted.Should().BeFalse();

        rig.ReleaseCopies.SetResult();
        await running.WaitAsync(HangGuard);

        replica.Lost.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task Lost_is_cancelled_when_the_wait_for_the_copies_throws()
    {
        await using var rig = new Rig();
        var running = rig.Start("garage");
        var replica = await rig.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);

        await rig.ClosePeerAsync();
        await rig.CopiesGoneCalled.WaitAsync(HangGuard);
        rig.ReleaseCopies.SetException(new InvalidOperationException("the copies could not be confirmed gone"));

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => running.WaitAsync(HangGuard));

        thrown.Message.Should().Contain("could not be confirmed");
        replica.Lost.IsCancellationRequested.Should().BeTrue();
        rig.Directory.TryGetLocal("garage").Should().BeNull();
    }

    [Fact]
    public async Task Stopping_cancels_lost_at_once_and_hands_the_session_to_the_stop()
    {
        await using var rig = new Rig();
        var running = rig.Start("garage");
        var replica = await rig.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);

        rig.Replica = replica;
        await rig.Stopping.CancelAsync();
        await rig.StopCalled.WaitAsync(HangGuard);

        rig.Events.Should().ContainInOrder("lost cancelled at stop: True", "stop");
        rig.Events.Should().NotContain(e => e.StartsWith("copies gone", StringComparison.Ordinal));
        replica.Lost.IsCancellationRequested.Should().BeTrue();
        rig.Directory.TryGetLocal("garage").Should().BeNull();

        rig.ReleaseStop.SetResult();
        var result = await running.WaitAsync(HangGuard);

        result.AskedToStop.Should().BeTrue();
        result.End.Should().BeNull();
        rig.Events.Should().NotContain(e => e.StartsWith("copies gone", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Stopping_after_the_session_ended_does_not_reach_the_stop_and_still_waits_for_the_copies()
    {
        await using var rig = new Rig();
        var running = rig.Start("garage");
        await rig.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);

        await rig.ClosePeerAsync();
        await rig.CopiesGoneCalled.WaitAsync(HangGuard);
        await rig.Stopping.CancelAsync();
        rig.ReleaseCopies.SetResult();
        var result = await running.WaitAsync(HangGuard);

        result.AskedToStop.Should().BeFalse();
        rig.Events.Should().NotContain("stop");
    }

    [Fact]
    public async Task An_abandoned_replica_ends_its_session_and_then_waits_for_the_copies()
    {
        await using var rig = new Rig();
        var running = rig.Start("garage");
        var replica = await rig.Directory.WaitForLocalAsync("garage", CancellationToken.None).WaitAsync(HangGuard);

        rig.Directory.Abandon(replica.ReplicaId, "the lease check failed");
        await rig.CopiesGoneCalled.WaitAsync(HangGuard);

        rig.Directory.TryGetLocal("garage").Should().BeNull();
        rig.CopiesGoneEnd.Should().NotBeNull("the session was ended before the copies were awaited");
        replica.Lost.IsCancellationRequested.Should().BeFalse();
        rig.ReleaseCopies.SetResult();
        var result = await running.WaitAsync(HangGuard);

        replica.Lost.IsCancellationRequested.Should().BeTrue();
        result.AskedToStop.Should().BeFalse();
        rig.Logs.Entries.Should().Contain(e => e.Level == LogLevel.Error && e.Message.Contains("is abandoned: the lease check failed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_failure_right_after_the_publish_still_unpublishes_waits_for_the_copies_and_cancels_lost()
    {
        await using var rig = new Rig();
        var waiting = rig.Directory.WaitForLocalAsync("garage", CancellationToken.None);
        var running = rig.Start("garage", published: _ => throw new InvalidOperationException("the step right after the publish failed"));
        var replica = await waiting.WaitAsync(HangGuard);

        await rig.CopiesGoneCalled.WaitAsync(HangGuard);
        rig.Directory.TryGetLocal("garage").Should().BeNull();
        replica.Lost.IsCancellationRequested.Should().BeFalse();
        rig.CopiesGoneEnd.Should().BeNull();
        rig.ReleaseCopies.SetResult();
        (await Assert.ThrowsAsync<InvalidOperationException>(() => running.WaitAsync(HangGuard))).Message.Should().Be("the step right after the publish failed");

        replica.Lost.IsCancellationRequested.Should().BeTrue();
    }

    private sealed class Rig : IAsyncDisposable
    {
        private readonly DuplexStreams streams = new();
        private readonly ILoggerFactory loggerFactory;
        private readonly PoolSessionHost host;
        private readonly TaskCompletionSource copiesGoneCalled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource stopCalled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task<PoolSessionResult>? running;

        public Rig()
        {
            loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(Logs).SetMinimumLevel(LogLevel.Trace));
            Directory = new PoolReplicaDirectory(loggerFactory.CreateLogger<PoolReplicaDirectory>(), TimeProvider.System);
            host = new PoolSessionHost(Directory, [], new FakeTimeProvider(), loggerFactory);
        }

        public PoolReplicaDirectory Directory { get; }

        public RecordingLoggerProvider Logs { get; } = new();

        public CancellationTokenSource Stopping { get; } = new();

        public ConcurrentQueue<string> EventLog { get; } = new();

        public IEnumerable<string> Events => EventLog.ToArray();

        public TaskCompletionSource ReleaseCopies { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseStop { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task CopiesGoneCalled => copiesGoneCalled.Task;

        public Task StopCalled => stopCalled.Task;

        public PoolSessionEnd? CopiesGoneEnd { get; private set; }

        public PoolReplica? Replica { get; set; }

        public Task<PoolSessionResult> Start(string poolId, Action<PoolReplica>? published = null)
        {
            var replicaId = PoolReplicaId.New();
            running = host.RunAsync(
                new PoolSessionRequest(
                    poolId,
                    replicaId,
                    4242,
                    streams.AInput,
                    streams.AOutput,
                    TimeSpan.FromSeconds(5),
                    async (end, _) =>
                    {
                        CopiesGoneEnd = end;
                        EventLog.Enqueue($"copies gone: {end}");
                        copiesGoneCalled.TrySetResult();
                        await ReleaseCopies.Task;
                    },
                    async stop =>
                    {
                        EventLog.Enqueue($"lost cancelled at stop: {Replica!.Lost.IsCancellationRequested}");
                        EventLog.Enqueue("stop");
                        stopCalled.TrySetResult();
                        await ReleaseStop.Task;
                        await stop.CancelSession();
                        await stop.Run;
                    },
                    Published: published),
                Stopping.Token);
            return running;
        }

        public async Task ClosePeerAsync() => await streams.BOutput.DisposeAsync();

        public async ValueTask DisposeAsync()
        {
            ReleaseCopies.TrySetResult();
            ReleaseStop.TrySetResult();
            await Stopping.CancelAsync();
            await streams.BOutput.DisposeAsync();
            if (running is not null)
            {
                try
                {
                    await running.WaitAsync(HangGuard);
                }
                catch (Exception exception) when (exception is not TimeoutException)
                {
                }
            }

            await streams.DisposeAsync();
            Stopping.Dispose();
            loggerFactory.Dispose();
        }
    }
}
