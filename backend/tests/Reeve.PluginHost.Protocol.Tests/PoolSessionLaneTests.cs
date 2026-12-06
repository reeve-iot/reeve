using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests;

public sealed class PoolSessionLaneTests
{
    private const int Calls = 20;

    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task Requests_of_one_lane_run_one_at_a_time_in_arrival_order()
    {
        await using var pair = new SessionPair();
        var rig = new GatedHandlers(Calls);
        pair.B.Handle("work", rig.Handle);
        await pair.StartAsync();

        var calls = Enumerable.Range(1, Calls).Select(number => CallAsync(pair, number, "x")).ToList();
        for (var number = 1; number <= Calls; number++)
        {
            await rig.Entered(number).WaitAsync(HangGuard);
            rig.Release(number);
        }

        await Task.WhenAll(calls).WaitAsync(HangGuard);
        rig.Order.Should().Equal(Enumerable.Range(1, Calls));
        rig.MaxConcurrent.Should().Be(1);
    }

    [Fact]
    public async Task Different_lanes_run_concurrently()
    {
        await using var pair = new SessionPair();
        var rig = new GatedHandlers(2);
        pair.B.Handle("work", rig.Handle);
        await pair.StartAsync();

        var first = CallAsync(pair, 1, "x");
        var second = CallAsync(pair, 2, "y");
        await rig.Entered(1).WaitAsync(HangGuard);
        await rig.Entered(2).WaitAsync(HangGuard);
        rig.Release(1);
        rig.Release(2);
        await Task.WhenAll(first, second).WaitAsync(HangGuard);

        rig.MaxConcurrent.Should().Be(2);
    }

    [Fact]
    public async Task A_request_without_a_lane_does_not_wait_for_a_lane()
    {
        await using var pair = new SessionPair();
        var rig = new GatedHandlers(2);
        pair.B.Handle("work", rig.Handle);
        await pair.StartAsync();

        var laned = CallAsync(pair, 1, "x");
        await rig.Entered(1).WaitAsync(HangGuard);
        var free = CallAsync(pair, 2, null);
        await rig.Entered(2).WaitAsync(HangGuard);
        rig.Release(2);
        await free.WaitAsync(HangGuard);
        laned.IsCompleted.Should().BeFalse();
        rig.Release(1);
        await laned.WaitAsync(HangGuard);
    }

    [Fact]
    public async Task A_cancelled_request_waiting_in_a_lane_is_answered_and_the_lane_continues()
    {
        await using var pair = new SessionPair();
        var rig = new GatedHandlers(3);
        pair.B.Handle("work", rig.Handle);
        pair.B.Handle("sync", (_, payload, _) => Task.FromResult(payload));
        await pair.StartAsync();
        using var cancellation = new CancellationTokenSource();

        var first = CallAsync(pair, 1, "x");
        await rig.Entered(1).WaitAsync(HangGuard);
        var second = CallAsync(pair, 2, "x", cancellation.Token);
        var third = CallAsync(pair, 3, "x");
        await cancellation.CancelAsync();
        await pair.A.CallAsync("sync", Json(0)).WaitAsync(HangGuard);
        rig.Release(1);
        await rig.Entered(3).WaitAsync(HangGuard);
        rig.Release(3);

        await first.WaitAsync(HangGuard);
        await third.WaitAsync(HangGuard);
        await second.Invoking(task => task).Should().ThrowAsync<OperationCanceledException>();
        rig.Order.Should().Equal(1, 3);
    }

    [Fact]
    public async Task Requests_waiting_in_a_lane_count_toward_the_inbound_limit()
    {
        await using var pair = new SessionPair(new PoolSessionOptions { MaxConcurrentInbound = 4 });
        var rig = new GatedHandlers(5);
        pair.B.Handle("work", rig.Handle);
        await pair.StartAsync();

        var admitted = Enumerable.Range(1, 4).Select(number => CallAsync(pair, number, "x")).ToList();
        var refused = CallAsync(pair, 5, "x");

        (await refused.Invoking(task => task).Should().ThrowAsync<PoolCallException>().WaitAsync(HangGuard)).Which.Code.Should().Be(PoolCallCodes.Busy);
        for (var number = 1; number <= 4; number++)
        {
            await rig.Entered(number).WaitAsync(HangGuard);
            rig.Release(number);
        }

        await Task.WhenAll(admitted).WaitAsync(HangGuard);
    }

    [Fact]
    public async Task A_request_whose_answer_cannot_be_written_does_not_stall_its_lane()
    {
        await using var streams = new DuplexStreams();
        await using var output = new FailingFirstWriteStream(streams.BOutput);
        var options = new PoolSessionOptions();
        await using var caller = new PoolSession(streams.AInput, streams.AOutput, options, new FakeTimeProvider(), NullLogger.Instance);
        await using var peer = new PoolSession(streams.BInput, output, options, new FakeTimeProvider(), NullLogger.Instance);
        peer.Handle("work", (_, payload, _) => Task.FromResult(payload));
        using var stop = new CancellationTokenSource();
        var callerRun = caller.RunAsync(stop.Token);
        var peerRun = peer.RunAsync(stop.Token);
        using var abandoned = new CancellationTokenSource();

        var first = caller.CallAsync("work", Json(1), meta: new Dictionary<string, string> { [PoolRequestMeta.Lane] = "x" }, cancellationToken: abandoned.Token);
        await output.FirstWriteFailed.WaitAsync(HangGuard);
        var second = await caller.CallAsync("work", Json(2), meta: new Dictionary<string, string> { [PoolRequestMeta.Lane] = "x" }).WaitAsync(HangGuard);

        second.GetInt32().Should().Be(2);
        await abandoned.CancelAsync();
        await first.Invoking(task => task).Should().ThrowAsync<OperationCanceledException>();
        await stop.CancelAsync();
        await Task.WhenAll(callerRun, peerRun);
    }

    private sealed class FailingFirstWriteStream(Stream inner) : Stream
    {
        private readonly TaskCompletionSource firstWriteFailed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int writes;

        public Task FirstWriteFailed => firstWriteFailed.Task;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref writes) == 1)
            {
                firstWriteFailed.SetResult();
                throw new InvalidOperationException("The write failed.");
            }

            await inner.WriteAsync(buffer, cancellationToken);
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        public override void Flush() => inner.Flush();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static Task<JsonElement> CallAsync(SessionPair pair, int number, string? lane, CancellationToken cancellationToken = default) =>
        pair.A.CallAsync(
            "work",
            Json(number),
            meta: lane is null ? null : new Dictionary<string, string> { [PoolRequestMeta.Lane] = lane },
            cancellationToken: cancellationToken);

    private static JsonElement Json(int number)
    {
        using var document = JsonDocument.Parse(number.ToString());
        return document.RootElement.Clone();
    }

    private sealed class GatedHandlers
    {
        private readonly Lock gate = new();
        private readonly List<int> order = [];
        private readonly TaskCompletionSource[] entered;
        private readonly TaskCompletionSource[] released;
        private int running;
        private int maxConcurrent;

        public GatedHandlers(int count)
        {
            entered = Enumerable.Range(0, count + 1).Select(_ => NewSignal()).ToArray();
            released = Enumerable.Range(0, count + 1).Select(_ => NewSignal()).ToArray();
        }

        public IReadOnlyList<int> Order
        {
            get
            {
                lock (gate)
                {
                    return [.. order];
                }
            }
        }

        public int MaxConcurrent
        {
            get
            {
                lock (gate)
                {
                    return maxConcurrent;
                }
            }
        }

        public Task Entered(int number) => entered[number].Task;

        public void Release(int number) => released[number].TrySetResult();

        public async Task<JsonElement> Handle(PoolRequestContext context, JsonElement payload, CancellationToken cancellationToken)
        {
            var number = payload.GetInt32();
            lock (gate)
            {
                order.Add(number);
                running++;
                maxConcurrent = Math.Max(maxConcurrent, running);
            }

            entered[number].TrySetResult();
            try
            {
                await released[number].Task.WaitAsync(cancellationToken);
                return payload;
            }
            finally
            {
                lock (gate)
                {
                    running--;
                }
            }
        }

        private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
