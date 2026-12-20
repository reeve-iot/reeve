using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Feeds;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginScopedStateFeedQueueTests
{
    private static readonly Guid Me = Guid.Parse("00000000-0000-0000-0000-0000000000a1");
    private static readonly Guid Other = Guid.Parse("00000000-0000-0000-0000-0000000000a2");
    private static readonly Guid DeviceA = Guid.Parse("00000000-0000-0000-0000-0000000000d1");
    private static readonly Guid DeviceB = Guid.Parse("00000000-0000-0000-0000-0000000000d2");
    private static readonly Guid DeviceC = Guid.Parse("00000000-0000-0000-0000-0000000000d3");
    private static readonly TimeSpan SignalTimeout = TimeSpan.FromSeconds(30);
    private static readonly int Capacity = PluginFeedSubscriberQueue<DeviceStateSnapshot>.Capacity;

    private readonly PluginDeviceOwnershipIndex _index = new();
    private readonly InfrastructureDeviceStateFeed _singleton = new(NullLogger<InfrastructureDeviceStateFeed>.Instance);

    public PluginScopedStateFeedQueueTests()
    {
        _index.Upsert("0xa", new OwnedDevice(Me, DeviceA, "Climate"));
        _index.Upsert("0xb", new OwnedDevice(Me, DeviceB, "Climate"));
        _index.Upsert("0xc", new OwnedDevice(Me, DeviceC, "Climate"));
    }

    private static DeviceStateSnapshot Snap(Guid device, int sequence) =>
        new(device, device == DeviceA ? "0xa" : device == DeviceB ? "0xb" : "0xc", $$"""{"n":{{sequence}}}""",
            DateTimeOffset.UnixEpoch.AddSeconds(sequence), SourceTimestampUtc: null);

    private static string Label(DeviceStateSnapshot snapshot) =>
        $"{(snapshot.LogicalDeviceId == DeviceA ? "A" : snapshot.LogicalDeviceId == DeviceB ? "B" : "C")}{snapshot.StateJson![5..^1]}";

    private static IEnumerable<string> Labels(string device, int from, int to) =>
        Enumerable.Range(from, to - from + 1).Select(i => $"{device}{i}");

    private PluginScopedDeviceStateFeed Scoped(Guid instanceId, ILogger? logger = null, TimeProvider? timeProvider = null) =>
        new(instanceId, PluginDeviceTypeScope.AllTypes, _index, _singleton, logger ?? NullLogger.Instance, timeProvider);

    private Task Publish(Guid device, int sequence) => _singleton.PublishAsync(Snap(device, sequence), CancellationToken.None);

    private async Task<(FeedRecorder<DeviceStateSnapshot> Received, TaskCompletionSource Release)> SubscribeBlockedOnFirstAsync(
        PluginScopedDeviceStateFeed scoped)
    {
        var first = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var received = new FeedRecorder<DeviceStateSnapshot>();
        scoped.Subscribe(async (snapshot, ct) =>
        {
            first.TrySetResult();
            await release.Task;
            await received.Handler(snapshot, ct);
        });
        await Publish(DeviceA, 0);
        await first.Task.WaitAsync(SignalTimeout);
        return (received, release);
    }

    [Fact]
    public async Task A_subscriber_whose_handler_does_not_return_delays_neither_the_publisher_nor_another_plugin()
    {
        using var slow = Scoped(Me);
        using var fast = Scoped(Other);
        var blocked = new TaskCompletionSource();
        slow.Subscribe((_, _) => blocked.Task);
        var delivered = new FeedRecorder<DeviceStateSnapshot>();
        fast.Subscribe(delivered.Handler);

        var publishes = Task.WhenAll(Enumerable.Range(0, 3).Select(i => Publish(DeviceA, i)));
        await publishes.WaitAsync(SignalTimeout);

        (await delivered.WaitForAsync(3)).Select(Label).Should().BeEquivalentTo(new[] { "A0", "A1", "A2" });
        blocked.SetResult();
    }

    [Fact]
    public async Task A_full_queue_replaces_the_queued_snapshot_of_the_same_source_and_keeps_every_other_source()
    {
        using var scoped = Scoped(Me);
        var (received, release) = await SubscribeBlockedOnFirstAsync(scoped);

        await Publish(DeviceB, 0);
        for (var i = 1; i <= Capacity + 9; i++) await Publish(DeviceA, i);
        release.SetResult();

        (await received.WaitForAsync(Capacity + 1)).Select(Label).Should().Equal(
            new[] { "A0", "B0" }.Concat(Labels("A", 1, Capacity - 2)).Append($"A{Capacity + 9}"));
    }

    [Fact]
    public async Task A_full_queue_makes_room_for_a_new_source_by_dropping_the_oldest_superseded_snapshot()
    {
        using var scoped = Scoped(Me);
        var (received, release) = await SubscribeBlockedOnFirstAsync(scoped);

        await Publish(DeviceB, 0);
        for (var i = 1; i <= Capacity - 1; i++) await Publish(DeviceA, i);
        await Publish(DeviceC, 0);
        release.SetResult();

        (await received.WaitForAsync(Capacity + 1)).Select(Label).Should().Equal(
            new[] { "A0", "B0" }.Concat(Labels("A", 2, Capacity - 1)).Append("C0"));
    }

    [Fact]
    public async Task A_full_queue_holding_only_latest_snapshots_still_takes_a_new_source()
    {
        using var scoped = Scoped(Me);
        var (received, release) = await SubscribeBlockedOnFirstAsync(scoped);
        var devices = Enumerable.Range(0, Capacity + 1).Select(i => (Id: Guid.NewGuid(), Source: $"0xdev{i}")).ToArray();
        foreach (var (id, source) in devices) _index.Upsert(source, new OwnedDevice(Me, id, "Climate"));

        foreach (var (id, source) in devices)
            await _singleton.PublishAsync(new DeviceStateSnapshot(id, source, "{}", DateTimeOffset.UnixEpoch), CancellationToken.None);
        release.SetResult();

        (await received.WaitForAsync(devices.Length + 1)).Skip(1).Select(s => s.LogicalDeviceId)
            .Should().Equal(devices.Select(d => d.Id), "the latest snapshot of a source is never dropped");
    }

    [Fact]
    public async Task Replaced_snapshots_are_reported_once_per_interval_with_how_many_were_lost()
    {
        var logger = new WarningLog();
        var time = new FakeTimeProvider();
        using var scoped = Scoped(Me, logger, time);
        var (_, release) = await SubscribeBlockedOnFirstAsync(scoped);

        for (var i = 1; i <= Capacity + 3; i++) await Publish(DeviceA, i);
        time.Advance(PluginFeedSubscriberQueue<DeviceStateSnapshot>.OverflowWarningInterval);
        await Publish(DeviceA, 1000);

        logger.LostCounts.Should().Equal(1, 3);
        release.SetResult();
    }

    [Fact]
    public async Task A_handler_that_throws_keeps_receiving_later_snapshots()
    {
        using var scoped = Scoped(Me);
        var received = new FeedRecorder<DeviceStateSnapshot>();
        scoped.Subscribe(async (snapshot, ct) =>
        {
            await received.Handler(snapshot, ct);
            throw new InvalidOperationException("plugin bug");
        });

        await Publish(DeviceA, 1);
        await Publish(DeviceA, 2);

        (await received.WaitForAsync(2)).Select(Label).Should().Equal("A1", "A2");
    }

    [Fact]
    public async Task Disposing_the_feed_cancels_the_token_of_a_running_handler_without_waiting_for_its_callbacks()
    {
        var scoped = Scoped(Me);
        var running = new TaskCompletionSource<CancellationToken>();
        using var callbackMayReturn = new ManualResetEventSlim();
        scoped.Subscribe(async (_, ct) =>
        {
            var cancelled = new TaskCompletionSource();
            using var registration = ct.Register(() =>
            {
                callbackMayReturn.Wait(SignalTimeout);
                cancelled.TrySetResult();
            });
            running.TrySetResult(ct);
            await cancelled.Task;
        });
        await Publish(DeviceA, 1);
        var token = await running.Task.WaitAsync(SignalTimeout);

        await Task.Run(scoped.Dispose).WaitAsync(SignalTimeout);

        token.IsCancellationRequested.Should().BeTrue();
        callbackMayReturn.Set();
    }

    private sealed class WarningLog : ILogger
    {
        private readonly List<long> _lost = [];

        public IReadOnlyList<long> LostCounts
        {
            get { lock (_lost) return _lost.ToArray(); }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel != LogLevel.Warning || state is not IReadOnlyList<KeyValuePair<string, object?>> values) return;
            if (values.FirstOrDefault(v => v.Key == "Dropped").Value is long lost)
            {
                lock (_lost) _lost.Add(lost);
            }
        }
    }
}
