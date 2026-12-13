using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Abstractions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster.Feeds;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster.Feeds;

public sealed class PooledFeedStateReceiverTests : IDisposable
{
    private static readonly Guid Device = PublisherRig.Device;
    private static readonly DateTimeOffset Captured = PublisherRig.Captured;

    private readonly FakeClusterBus bus = new();
    private readonly InfrastructureTypedDeviceStateFeed localTyped = new(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance);
    private readonly PooledFeedStateReceiver receiver;
    private readonly List<DeviceStateSnapshot> states = [];
    private readonly List<TypedDeviceSnapshot> typed = [];

    public PooledFeedStateReceiverTests() =>
        receiver = new PooledFeedStateReceiver(bus, localTyped, NullLogger<PooledFeedStateReceiver>.Instance);

    public void Dispose() => receiver.Dispose();

    private Task OnState(DeviceStateSnapshot snapshot, CancellationToken cancellationToken)
    {
        states.Add(snapshot);
        return Task.CompletedTask;
    }

    private Task OnTyped(TypedDeviceSnapshot snapshot, CancellationToken cancellationToken)
    {
        typed.Add(snapshot);
        return Task.CompletedTask;
    }

    private static PooledFeedStateMessage State(string source, string json = "{}", DateTimeOffset? observed = null, IReadOnlyDictionary<string, string?>? canonical = null) =>
        PooledFeedStateMessage.OfState(new DeviceStateSnapshot(Device, source, json, Captured, observed) { CanonicalState = canonical });

    private static PooledFeedStateMessage Typed(string source, Guid stampSource, long version) =>
        PooledFeedStateMessage.OfTyped(
            new TypedDeviceSnapshot(
                Device, source, "Light", true, new Dictionary<string, JsonElement> { ["on"] = JsonSerializer.SerializeToElement(true) }, Captured),
            new PooledFeedStamp(stampSource, version));

    private Task LocalTypedAsync(string source, Guid stampSource, long version) =>
        localTyped.PublishAsync(
            new TypedDeviceSnapshot(Device, source, "Light", true, new Dictionary<string, JsonElement>(), Captured),
            new Dictionary<string, CanonicalCapabilityStateValue?>(),
            new InfrastructureTypedDeviceStateFeed.CanonicalStateStamp(stampSource, version),
            CancellationToken.None);

    [Fact]
    public async Task A_foreign_state_reaches_a_handler_with_every_field()
    {
        receiver.State.Subscribe(OnState);
        var canonical = new Dictionary<string, string?> { ["on"] = "true", ["level"] = null };
        var observed = new DateTimeOffset(2026, 12, 2, 9, 14, 58, TimeSpan.Zero);

        await bus.DeliverAsync(ClusterChannels.PooledFeedStates, State("0xabc", """{"n":1}""", observed, canonical));

        var arrived = states.Should().ContainSingle().Which;
        (arrived.LogicalDeviceId, arrived.SourceId, arrived.StateJson, arrived.CapturedAtUtc, arrived.SourceTimestampUtc).Should()
            .Be((Device, "0xabc", """{"n":1}""", Captured, observed));
        arrived.CanonicalState.Should().BeEquivalentTo(canonical);
    }

    [Fact]
    public async Task A_foreign_plain_state_delivered_twice_reaches_the_handler_twice()
    {
        receiver.State.Subscribe(OnState);

        await bus.DeliverAsync(ClusterChannels.PooledFeedStates, State("0xabc"));
        await bus.DeliverAsync(ClusterChannels.PooledFeedStates, State("0xabc"));

        states.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_foreign_typed_state_reaches_a_handler_with_its_properties()
    {
        receiver.Typed.Subscribe(OnTyped);

        await bus.DeliverAsync(ClusterChannels.PooledFeedStates, Typed("0xlock", Guid.NewGuid(), 1));

        var arrived = typed.Should().ContainSingle().Which;
        (arrived.LogicalDeviceId, arrived.SourceId, arrived.DeviceType, arrived.Online, arrived.CapturedAtUtc).Should()
            .Be((Device, "0xlock", "Light", true, Captured));
        arrived.Properties["on"].GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task A_foreign_typed_state_older_than_the_local_one_is_dropped_and_a_newer_one_is_delivered_once()
    {
        var source = Guid.NewGuid();
        receiver.Typed.Subscribe(OnTyped);
        await LocalTypedAsync("0xlock", source, 5);

        await bus.DeliverAsync(ClusterChannels.PooledFeedStates, Typed("0xlock", source, 4));
        typed.Should().BeEmpty();

        await bus.DeliverAsync(ClusterChannels.PooledFeedStates, Typed("0xlock", source, 5));
        typed.Should().BeEmpty();

        await bus.DeliverAsync(ClusterChannels.PooledFeedStates, Typed("0xlock", source, 6));
        typed.Should().ContainSingle();

        await bus.DeliverAsync(ClusterChannels.PooledFeedStates, Typed("0xlock", source, 6));
        typed.Should().ContainSingle();
    }

    [Fact]
    public async Task The_version_of_one_source_does_not_hold_back_another()
    {
        receiver.Typed.Subscribe(OnTyped);
        await LocalTypedAsync("0xone", Guid.NewGuid(), 50);

        await bus.DeliverAsync(ClusterChannels.PooledFeedStates, Typed("0xtwo", Guid.NewGuid(), 1));

        typed.Should().ContainSingle();
    }

    [Fact]
    public async Task A_message_of_an_unknown_kind_is_ignored()
    {
        receiver.State.Subscribe(OnState);
        receiver.Typed.Subscribe(OnTyped);

        await bus.DeliverAsync(ClusterChannels.PooledFeedStates, State("0xabc") with { Kind = "future-kind" });

        states.Should().BeEmpty();
        typed.Should().BeEmpty();
    }

    [Fact]
    public async Task A_typed_state_that_loses_the_race_to_a_newer_one_is_never_delivered_after_it()
    {
        var source = Guid.NewGuid();
        var delivered = new List<string>();
        var olderEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var olderMayFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        receiver.Typed.Subscribe(async (snapshot, _) =>
        {
            if (snapshot.SourceId == "older")
            {
                olderEntered.SetResult();
                await olderMayFinish.Task;
            }

            lock (delivered)
            {
                delivered.Add(snapshot.SourceId);
            }
        });

        var older = bus.DeliverAsync(ClusterChannels.PooledFeedStates, Typed("older", source, 6));
        await olderEntered.Task;
        var newer = bus.DeliverAsync(ClusterChannels.PooledFeedStates, Typed("newer", source, 7));
        olderMayFinish.SetResult();
        await Task.WhenAll(older, newer);

        delivered.Last().Should().Be("newer");
    }

    [Fact]
    public async Task A_local_typed_state_is_not_held_up_while_the_bus_subscription_is_being_released()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var slowReceiver = new PooledFeedStateReceiver(new SlowReleaseBus(releasing, gate.Task), localTyped, NullLogger<PooledFeedStateReceiver>.Instance);
        Func<TypedDeviceSnapshot, CancellationToken, Task> handler = OnTyped;
        slowReceiver.Typed.Subscribe(handler);

        var unsubscribe = Task.Run(() => slowReceiver.Typed.Unsubscribe(handler));
        await releasing.Task;
        var published = Task.Run(() => LocalTypedAsync("0xlock", Guid.NewGuid(), 1));
        var finishedFirst = await Task.WhenAny(published, Task.Delay(TimeSpan.FromSeconds(30)));
        gate.SetResult();
        await unsubscribe;

        finishedFirst.Should().BeSameAs(published);
    }

    private sealed class SlowReleaseBus(TaskCompletionSource releasing, Task gate) : IClusterBus
    {
        public Task PublishAsync<T>(string channel, T payload, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<long> PublishCountedAsync<T>(string channel, T payload, CancellationToken cancellationToken = default) => Task.FromResult(0L);

        public IDisposable Subscribe<T>(string channel, Func<T, CancellationToken, Task> handler, Func<CancellationToken, Task>? onReconcile = null) =>
            new Subscription(releasing, gate);

        private sealed class Subscription(TaskCompletionSource releasing, Task gate) : IDisposable
        {
            public void Dispose()
            {
                releasing.SetResult();
                gate.GetAwaiter().GetResult();
            }
        }
    }

    [Fact]
    public async Task A_typed_message_without_a_stamp_cannot_be_ordered_and_is_dropped()
    {
        receiver.Typed.Subscribe(OnTyped);

        await bus.DeliverAsync(ClusterChannels.PooledFeedStates, Typed("0xlock", Guid.NewGuid(), 1) with { Stamp = null });

        typed.Should().BeEmpty();
    }

    [Fact]
    public async Task A_handler_that_throws_does_not_stop_the_others()
    {
        receiver.State.Subscribe((_, _) => throw new InvalidOperationException("the handler failed"));
        receiver.State.Subscribe(OnState);

        await bus.DeliverAsync(ClusterChannels.PooledFeedStates, State("0xabc"));

        states.Should().ContainSingle();
    }

    [Fact]
    public void The_bus_is_listened_to_from_the_first_handler_of_either_feed_until_the_last_is_removed()
    {
        Func<DeviceStateSnapshot, CancellationToken, Task> state = OnState;
        Func<TypedDeviceSnapshot, CancellationToken, Task> typedHandler = OnTyped;
        bus.HandlerCount(ClusterChannels.PooledFeedStates).Should().Be(0);

        receiver.State.Subscribe(state);
        receiver.Typed.Subscribe(typedHandler);
        bus.HandlerCount(ClusterChannels.PooledFeedStates).Should().Be(1);

        receiver.State.Unsubscribe(state);
        bus.HandlerCount(ClusterChannels.PooledFeedStates).Should().Be(1);

        receiver.Typed.Unsubscribe(typedHandler);
        bus.HandlerCount(ClusterChannels.PooledFeedStates).Should().Be(0);
        receiver.Listening.Should().BeFalse();
    }

    [Fact]
    public async Task A_second_subscription_of_the_same_handler_is_one_subscription()
    {
        Func<DeviceStateSnapshot, CancellationToken, Task> state = OnState;
        receiver.State.Subscribe(state);
        receiver.State.Subscribe(state);

        await bus.DeliverAsync(ClusterChannels.PooledFeedStates, State("0xabc"));
        states.Should().ContainSingle();

        receiver.State.Unsubscribe(state);
        bus.HandlerCount(ClusterChannels.PooledFeedStates).Should().Be(0);
    }

    [Fact]
    public async Task A_removed_handler_receives_nothing_and_the_receiver_publishes_nothing_itself()
    {
        Func<DeviceStateSnapshot, CancellationToken, Task> state = OnState;
        receiver.State.Subscribe(state);
        await bus.DeliverAsync(ClusterChannels.PooledFeedStates, State("0xabc"));
        receiver.State.Unsubscribe(state);

        await bus.DeliverAsync(ClusterChannels.PooledFeedStates, State("0xabc"));

        states.Should().ContainSingle();
        bus.Published.Should().BeEmpty();
    }
}
