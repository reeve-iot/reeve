using System.Text.Json;
using AwesomeAssertions;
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
