using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Feeds;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol.Feeds;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.PluginHost.Tests.Feeds;

public sealed class PoolStateFeedsTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);
    private static readonly Guid DeviceA = Guid.Parse("00000000-0000-0000-0000-0000000000d1");
    private static readonly Guid DeviceB = Guid.Parse("00000000-0000-0000-0000-0000000000d2");

    private sealed class Fixture : IAsyncDisposable
    {
        public Fixture()
        {
            Feeds = new PoolStateFeeds(InstanceId, Clock, Logs.CreateLogger("feeds"));
        }

        public Guid InstanceId { get; } = Guid.NewGuid();

        public FakeTimeProvider Clock { get; } = new(DateTimeOffset.UnixEpoch);

        public RecordingLoggerFactory Logs { get; } = new();

        public PoolStateFeeds Feeds { get; }

        public void Deliver(Guid device, int sequence) => Feeds.Deliver(StateDelivery(device, sequence));

        public void DeliverFrom(Guid sender, long order, Guid device, int sequence) => Feeds.Deliver(StateDelivery(device, sequence, sender, order));

        public ValueTask DisposeAsync() => Feeds.DisposeAsync();
    }

    private static readonly Guid StampSource = Guid.Parse("00000000-0000-0000-0000-0000000000c5");
    private static readonly Guid Sender = Guid.Parse("00000000-0000-0000-0000-00000000005e");

    private static FeedDelivery StateDelivery(Guid device, int sequence, Guid? sender = null, long? order = null) =>
        new(FeedChannel.State, JsonSerializer.SerializeToUtf8Bytes(
            new StateSnapshotWire(device, "source-" + device.ToString("N")[^2..], $$"""{"n":{{sequence}}}""", DateTimeOffset.UnixEpoch.AddSeconds(sequence), null, new Dictionary<string, string?> { ["power"] = "on", ["mode"] = null }),
            PoolFeedJson.Default.StateSnapshotWire), sender ?? Sender, order ?? sequence);

    private static int SequenceOf(DeviceStateSnapshot snapshot) => JsonDocument.Parse(snapshot.StateJson!).RootElement.GetProperty("n").GetInt32();

    private static string Label(DeviceStateSnapshot snapshot) => $"{(snapshot.LogicalDeviceId == DeviceA ? "A" : "B")}{SequenceOf(snapshot)}";

    private sealed class Recorder
    {
        private readonly Lock gate = new();
        private readonly List<string> labels = [];
        private readonly List<(Func<List<string>, bool> Condition, TaskCompletionSource Signal)> waiting = [];
        private int running;
        private int overlapped;

        public IReadOnlyList<string> Labels
        {
            get
            {
                lock (gate)
                {
                    return [.. labels];
                }
            }
        }

        public bool Overlapped => Volatile.Read(ref overlapped) > 0;

        public Task Handle(DeviceStateSnapshot snapshot, CancellationToken cancellationToken) => Record(snapshot, null);

        public Task WhenCount(int count) => When(held => held.Count >= count);

        public Task WhenLabel(string label) => When(held => held.Contains(label));

        private Task When(Func<List<string>, bool> condition)
        {
            lock (gate)
            {
                if (condition(labels))
                {
                    return Task.CompletedTask;
                }

                var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waiting.Add((condition, signal));
                return signal.Task.WaitAsync(Guard);
            }
        }

        public async Task Record(DeviceStateSnapshot snapshot, Task? hold)
        {
            if (Interlocked.Increment(ref running) > 1)
            {
                Interlocked.Increment(ref overlapped);
            }

            try
            {
                if (hold is not null)
                {
                    await hold;
                }

                lock (gate)
                {
                    labels.Add(Label(snapshot));
                    foreach (var (condition, signal) in waiting.ToList())
                    {
                        if (condition(labels))
                        {
                            waiting.Remove((condition, signal));
                            signal.TrySetResult();
                        }
                    }
                }
            }
            finally
            {
                Interlocked.Decrement(ref running);
            }
        }
    }

    [Fact]
    public async Task A_state_delivery_reaches_the_handler_with_every_member()
    {
        await using var fixture = new Fixture();
        var received = new TaskCompletionSource<DeviceStateSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Feeds.State.Subscribe((snapshot, _) =>
        {
            received.TrySetResult(snapshot);
            return Task.CompletedTask;
        });

        fixture.Deliver(DeviceA, 7);

        var snapshot = await received.Task.WaitAsync(Guard);
        snapshot.LogicalDeviceId.Should().Be(DeviceA);
        snapshot.StateJson.Should().Be("""{"n":7}""");
        snapshot.CapturedAtUtc.Should().Be(DateTimeOffset.UnixEpoch.AddSeconds(7));
        snapshot.CanonicalState.Should().BeEquivalentTo(new Dictionary<string, string?> { ["power"] = "on", ["mode"] = null });
    }

    [Fact]
    public async Task A_typed_delivery_keeps_its_property_values()
    {
        await using var fixture = new Fixture();
        var received = new TaskCompletionSource<TypedDeviceSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Feeds.Typed.Subscribe((snapshot, _) =>
        {
            received.TrySetResult(snapshot);
            return Task.CompletedTask;
        });
        var properties = new Dictionary<string, JsonElement>
        {
            ["level"] = JsonElement.Parse("42"),
            ["name"] = JsonElement.Parse("\"lamp\""),
            ["nested"] = JsonElement.Parse("{\"a\":[1,2]}"),
        };

        fixture.Feeds.Deliver(new FeedDelivery(FeedChannel.Typed, JsonSerializer.SerializeToUtf8Bytes(
            new TypedSnapshotWire(DeviceB, "source-2", "light", true, properties, DateTimeOffset.UnixEpoch.AddHours(3), StampSource, 1), PoolFeedJson.Default.TypedSnapshotWire), Sender, 1));

        var snapshot = await received.Task.WaitAsync(Guard);
        snapshot.LogicalDeviceId.Should().Be(DeviceB);
        snapshot.DeviceType.Should().Be("light");
        snapshot.Online.Should().BeTrue();
        snapshot.Properties["level"].GetInt32().Should().Be(42);
        snapshot.Properties["name"].GetString().Should().Be("lamp");
        snapshot.Properties["nested"].GetRawText().Should().Be("""{"a":[1,2]}""");
    }

    [Fact]
    public async Task A_state_delivery_reaches_no_typed_handler_and_a_typed_one_reaches_no_state_handler()
    {
        await using var fixture = new Fixture();
        var recorder = new Recorder();
        var typed = 0;
        fixture.Feeds.State.Subscribe(recorder.Handle);
        fixture.Feeds.Typed.Subscribe((_, _) =>
        {
            Interlocked.Increment(ref typed);
            return Task.CompletedTask;
        });

        fixture.Deliver(DeviceA, 1);
        fixture.Deliver(DeviceA, 2);
        await recorder.WhenCount(2);

        typed.Should().Be(0);
    }

    [Fact]
    public async Task Subscribing_the_same_handler_twice_delivers_once()
    {
        await using var fixture = new Fixture();
        var recorder = new Recorder();

        fixture.Feeds.State.Subscribe(recorder.Handle);
        fixture.Feeds.State.Subscribe(recorder.Handle);
        fixture.Deliver(DeviceA, 1);
        await recorder.WhenCount(1);
        fixture.Deliver(DeviceA, 2);
        await recorder.WhenCount(2);

        recorder.Labels.Should().Equal("A1", "A2");
    }

    [Fact]
    public async Task Two_handlers_each_get_every_snapshot()
    {
        await using var fixture = new Fixture();
        var first = new Recorder();
        var second = new Recorder();
        fixture.Feeds.State.Subscribe(first.Handle);
        fixture.Feeds.State.Subscribe(second.Handle);

        fixture.Deliver(DeviceA, 1);
        fixture.Deliver(DeviceB, 1);
        await first.WhenCount(2);
        await second.WhenCount(2);

        first.Labels.Should().BeEquivalentTo(["A1", "B1"]);
        second.Labels.Should().BeEquivalentTo(["A1", "B1"]);
    }

    [Fact]
    public async Task A_handler_gets_one_snapshot_at_a_time_and_each_devices_snapshots_in_order()
    {
        await using var fixture = new Fixture();
        var recorder = new Recorder();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Feeds.State.Subscribe(async (snapshot, _) =>
        {
            entered.TrySetResult();
            await recorder.Record(snapshot, release.Task);
        });

        fixture.Deliver(DeviceA, 1);
        await entered.Task.WaitAsync(Guard);
        for (var sequence = 2; sequence <= 20; sequence++)
        {
            fixture.Deliver(sequence % 2 == 0 ? DeviceA : DeviceB, sequence);
        }

        release.SetResult();
        await recorder.WhenCount(20);

        recorder.Overlapped.Should().BeFalse();
        recorder.Labels.Where(label => label[0] == 'A').Select(label => int.Parse(label[1..])).Should().BeInAscendingOrder();
        recorder.Labels.Where(label => label[0] == 'B').Select(label => int.Parse(label[1..])).Should().BeInAscendingOrder();
    }

    [Fact]
    public async Task A_handler_that_falls_behind_loses_the_intermediate_states_of_a_device_and_never_its_latest()
    {
        await using var fixture = new Fixture();
        var recorder = new Recorder();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Feeds.State.Subscribe(async (snapshot, _) =>
        {
            entered.TrySetResult();
            await recorder.Record(snapshot, release.Task);
        });
        var total = PluginFeedSubscriberQueue<DeviceStateSnapshot>.Capacity * 2;

        fixture.Deliver(DeviceA, 0);
        await entered.Task.WaitAsync(Guard);
        for (var sequence = 1; sequence <= total; sequence++)
        {
            fixture.Deliver(DeviceA, sequence);
        }

        release.SetResult();
        await recorder.WhenLabel($"A{total}");

        recorder.Labels.Count.Should().BeLessThan(total + 1);
        recorder.Labels.Select(label => int.Parse(label[1..])).Should().BeInAscendingOrder();
        recorder.Labels[^1].Should().Be($"A{total}");
    }

    [Fact]
    public async Task A_snapshot_that_arrives_after_a_newer_one_of_the_same_device_from_the_same_sender_is_dropped()
    {
        await using var fixture = new Fixture();
        var recorder = new Recorder();
        fixture.Feeds.State.Subscribe(recorder.Handle);

        fixture.DeliverFrom(Sender, 5, DeviceA, 105);
        fixture.DeliverFrom(Sender, 3, DeviceA, 103);
        fixture.DeliverFrom(Sender, 5, DeviceA, 205);
        fixture.DeliverFrom(Sender, 6, DeviceA, 106);
        await recorder.WhenLabel("A106");

        recorder.Labels.Should().Equal("A105", "A106");
    }

    [Fact]
    public async Task The_order_of_one_device_does_not_hold_back_another_device_or_a_snapshot_of_another_sender()
    {
        await using var fixture = new Fixture();
        var recorder = new Recorder();
        var other = Guid.Parse("00000000-0000-0000-0000-0000000000f0");
        fixture.Feeds.State.Subscribe(recorder.Handle);

        fixture.DeliverFrom(Sender, 9, DeviceA, 1);
        fixture.DeliverFrom(Sender, 1, DeviceB, 2);
        fixture.DeliverFrom(other, 2, DeviceA, 3);
        await recorder.WhenCount(3);

        recorder.Labels.Should().BeEquivalentTo(["A1", "B2", "A3"]);
    }

    [Fact]
    public async Task A_typed_snapshot_is_ordered_apart_from_a_state_snapshot_of_the_same_device()
    {
        await using var fixture = new Fixture();
        var typed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var received = 0;
        fixture.Feeds.State.Subscribe((_, _) => Task.CompletedTask);
        fixture.Feeds.Typed.Subscribe((_, _) =>
        {
            if (Interlocked.Increment(ref received) == 1)
            {
                typed.TrySetResult();
            }

            return Task.CompletedTask;
        });

        fixture.DeliverFrom(Sender, 50, DeviceA, 1);
        fixture.Feeds.Deliver(new FeedDelivery(FeedChannel.Typed, JsonSerializer.SerializeToUtf8Bytes(
            new TypedSnapshotWire(DeviceA, "source-" + DeviceA.ToString("N")[^2..], "light", true, new Dictionary<string, JsonElement>(), DateTimeOffset.UnixEpoch, StampSource, 1), PoolFeedJson.Default.TypedSnapshotWire), Sender, 1));

        await typed.Task.WaitAsync(Guard);
    }

    [Fact]
    public async Task A_slow_handler_holds_back_only_its_own_subscription()
    {
        await using var fixture = new Fixture();
        var slow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var quick = new Recorder();
        fixture.Feeds.State.Subscribe(async (_, _) =>
        {
            entered.TrySetResult();
            await slow.Task;
        });
        fixture.Feeds.State.Subscribe(quick.Handle);

        fixture.Deliver(DeviceA, 1);
        await entered.Task.WaitAsync(Guard);
        fixture.Deliver(DeviceA, 2);
        await quick.WhenCount(2);

        quick.Labels.Should().Equal("A1", "A2");
        slow.SetResult();
    }

    [Fact]
    public async Task A_handler_that_does_not_finish_in_thirty_seconds_has_its_token_cancelled_and_the_next_snapshot_is_delivered()
    {
        await using var fixture = new Fixture();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var next = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Feeds.State.Subscribe(async (snapshot, token) =>
        {
            if (SequenceOf(snapshot) == 1)
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.Infinite, token).ContinueWith(_ => cancelled.TrySetResult());
                return;
            }

            next.TrySetResult(SequenceOf(snapshot));
        });
        fixture.Deliver(DeviceA, 1);
        await entered.Task.WaitAsync(Guard);
        fixture.Deliver(DeviceA, 2);

        fixture.Clock.Advance(TimeSpan.FromSeconds(29));
        cancelled.Task.IsCompleted.Should().BeFalse();
        fixture.Clock.Advance(TimeSpan.FromSeconds(1));

        await cancelled.Task.WaitAsync(Guard);
        (await next.Task.WaitAsync(Guard)).Should().Be(2);
        await fixture.Logs.WaitForAsync(entry => entry.Level == LogLevel.Warning && entry.Message.Contains("did not finish", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_handler_that_returns_the_moment_its_token_is_cancelled_still_has_the_missed_deadline_logged()
    {
        await using var fixture = new Fixture();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Feeds.State.Subscribe((_, token) =>
        {
            var finished = new TaskCompletionSource();
            token.Register(() => finished.TrySetResult());
            entered.TrySetResult();
            return finished.Task;
        });
        fixture.Deliver(DeviceA, 1);
        await entered.Task.WaitAsync(Guard);

        fixture.Clock.Advance(TimeSpan.FromSeconds(30));

        await fixture.Logs.WaitForAsync(entry => entry.Level == LogLevel.Warning && entry.Message.Contains("did not finish", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_handler_that_ignores_its_token_does_not_hold_the_next_snapshot_past_the_deadline()
    {
        await using var fixture = new Fixture();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Feeds.State.Subscribe(async (snapshot, _) =>
        {
            if (SequenceOf(snapshot) == 1)
            {
                entered.TrySetResult();
                await gate.Task;
                return;
            }

            next.TrySetResult();
        });
        fixture.Deliver(DeviceA, 1);
        await entered.Task.WaitAsync(Guard);
        fixture.Deliver(DeviceA, 2);

        fixture.Clock.Advance(TimeSpan.FromSeconds(30));

        await next.Task.WaitAsync(Guard);
        gate.SetResult();
    }

    [Fact]
    public async Task A_handler_that_throws_does_not_stop_the_deliveries_after_it()
    {
        await using var fixture = new Fixture();
        var recorder = new Recorder();
        fixture.Feeds.State.Subscribe((snapshot, token) => SequenceOf(snapshot) == 1 ? throw new InvalidOperationException("boom") : recorder.Handle(snapshot, token));

        fixture.Deliver(DeviceA, 1);
        fixture.Deliver(DeviceA, 2);

        await recorder.WhenCount(1);
        recorder.Labels.Should().Equal("A2");
    }

    [Fact]
    public async Task Unsubscribing_cancels_the_running_handlers_token_and_later_snapshots_reach_nobody()
    {
        await using var fixture = new Fixture();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        Func<DeviceStateSnapshot, CancellationToken, Task> handler = async (_, token) =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token).ContinueWith(_ => cancelled.TrySetResult());
        };
        fixture.Feeds.State.Subscribe(handler);
        fixture.Deliver(DeviceA, 1);
        await entered.Task.WaitAsync(Guard);
        fixture.Deliver(DeviceA, 2);

        fixture.Feeds.State.Unsubscribe(handler);
        fixture.Deliver(DeviceA, 3);

        await cancelled.Task.WaitAsync(Guard);
        Volatile.Read(ref calls).Should().Be(1);
    }

    [Fact]
    public async Task Subscribing_again_after_an_unsubscribe_delivers_the_next_snapshot()
    {
        await using var fixture = new Fixture();
        var recorder = new Recorder();
        fixture.Feeds.State.Subscribe(recorder.Handle);
        fixture.Feeds.State.Unsubscribe(recorder.Handle);

        fixture.Feeds.State.Subscribe(recorder.Handle);
        fixture.Deliver(DeviceA, 5);

        await recorder.WhenCount(1);
        recorder.Labels.Should().Equal("A5");
    }

    [Fact]
    public async Task A_delivery_nobody_subscribed_to_is_dropped_without_a_failure()
    {
        await using var fixture = new Fixture();

        var deliver = () => fixture.Deliver(DeviceA, 1);

        deliver.Should().NotThrow();
    }

    [Fact]
    public async Task A_delivery_that_cannot_be_read_is_dropped_with_a_warning_and_later_ones_still_arrive()
    {
        await using var fixture = new Fixture();
        var recorder = new Recorder();
        fixture.Feeds.State.Subscribe(recorder.Handle);

        fixture.Feeds.Deliver(new FeedDelivery(FeedChannel.State, "not json"u8.ToArray(), Sender, 1));
        fixture.Deliver(DeviceA, 1);

        await recorder.WhenCount(1);
        fixture.Logs.Entries.Should().Contain(entry => entry.Level == LogLevel.Warning && entry.Message.Contains("could not be read", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Subscribing_after_the_feeds_were_disposed_throws_and_a_delivery_reaches_nobody()
    {
        var fixture = new Fixture();
        var recorder = new Recorder();
        fixture.Feeds.State.Subscribe(recorder.Handle);
        await fixture.DisposeAsync();

        var subscribe = () => fixture.Feeds.State.Subscribe(new Recorder().Handle);
        fixture.Deliver(DeviceA, 1);

        subscribe.Should().Throw<ObjectDisposedException>();
        recorder.Labels.Should().BeEmpty();
    }

    private static FeedDelivery TypedDelivery(Guid sender, long order, Guid stampSource, long version, string deviceType) =>
        new(FeedChannel.Typed, JsonSerializer.SerializeToUtf8Bytes(
            new TypedSnapshotWire(DeviceA, "source-a", deviceType, true, new Dictionary<string, JsonElement>(), DateTimeOffset.UnixEpoch, stampSource, version), PoolFeedJson.Default.TypedSnapshotWire), sender, order);

    private static async Task<List<string>> TypedSeenAsync(Fixture fixture, params FeedDelivery[] deliveries)
    {
        var seen = new List<string>();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Feeds.Typed.Subscribe((snapshot, _) =>
        {
            lock (seen)
            {
                seen.Add(snapshot.DeviceType);
                if (snapshot.DeviceType == "last")
                {
                    done.TrySetResult();
                }
            }

            return Task.CompletedTask;
        });
        foreach (var delivery in deliveries)
        {
            fixture.Feeds.Deliver(delivery);
        }

        fixture.Feeds.Deliver(TypedDelivery(Guid.NewGuid(), 1, Guid.NewGuid(), 1, "last"));
        await done.Task.WaitAsync(Guard);
        lock (seen)
        {
            return [.. seen];
        }
    }

    [Fact]
    public async Task A_typed_snapshot_whose_version_is_not_newer_than_one_already_accepted_is_dropped_whichever_replica_sent_it()
    {
        await using var fixture = new Fixture();
        var other = Guid.Parse("00000000-0000-0000-0000-0000000000f1");

        var seen = await TypedSeenAsync(
            fixture,
            TypedDelivery(Sender, 1, StampSource, 5, "v5"),
            TypedDelivery(other, 1, StampSource, 3, "v3"),
            TypedDelivery(other, 2, StampSource, 5, "v5-again"),
            TypedDelivery(other, 3, StampSource, 6, "v6"));

        seen.Should().Equal("v5", "v6", "last");
    }

    [Fact]
    public async Task The_version_order_of_one_source_does_not_hold_back_another_source()
    {
        await using var fixture = new Fixture();

        var seen = await TypedSeenAsync(
            fixture,
            TypedDelivery(Sender, 1, StampSource, 9, "first-source"),
            TypedDelivery(Sender, 2, Guid.Parse("00000000-0000-0000-0000-0000000000c6"), 1, "second-source"));

        seen.Should().Equal("first-source", "second-source", "last");
    }
}
