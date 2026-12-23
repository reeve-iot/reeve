using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using NSubstitute;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginScopedDeviceStateFeedTests
{
    private static readonly Guid Me = Guid.Parse("00000000-0000-0000-0000-0000000000a1");
    private static readonly Guid Other = Guid.Parse("00000000-0000-0000-0000-0000000000a2");
    private static readonly Guid OwnedLockId = Guid.Parse("00000000-0000-0000-0000-0000000000d1");
    private static readonly Guid OtherClimateId = Guid.Parse("00000000-0000-0000-0000-0000000000d2");
    private static readonly Guid OtherLockId = Guid.Parse("00000000-0000-0000-0000-0000000000d3");

    private static DeviceStateSnapshot Snap(Guid logicalId, string sourceId) =>
        new(logicalId, sourceId, "{}", DateTimeOffset.UtcNow, SourceTimestampUtc: null);

    [Fact]
    public async Task Relays_own_and_allowed_other_filters_disallowed_other()
    {
        var owned = new FakeDeviceView();
        var index = owned.Index;
        owned.Own("0xownedlock", new OwnedDevice(Me, OwnedLockId, "lock"));
        owned.Own("0xotherclimate", new OwnedDevice(Other, OtherClimateId, "climate"));
        owned.Own("0xotherlock", new OwnedDevice(Other, OtherLockId, "lock"));
        var singleton = new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance);
        var wrapper = new PluginScopedDeviceStateFeed(Me, PluginDeviceTypeScope.FromNames(["Climate"]), index, singleton, NullLogger.Instance);

        var delivered = new FeedRecorder<DeviceStateSnapshot>();
        wrapper.Subscribe(delivered.Handler);

        await singleton.PublishAsync(Snap(OtherLockId, "0xotherlock"), CancellationToken.None);
        await singleton.PublishAsync(Snap(OwnedLockId, "0xownedlock"), CancellationToken.None);
        await singleton.PublishAsync(Snap(OtherClimateId, "0xotherclimate"), CancellationToken.None);

        (await delivered.WaitForAsync(2)).Select(s => s.LogicalDeviceId).Should().Equal(OwnedLockId, OtherClimateId);
    }

    [Fact]
    public async Task A_source_reported_under_the_wrong_device_or_unknown_to_the_index_is_not_relayed()
    {
        var owned = new FakeDeviceView();
        var index = owned.Index;
        owned.Own("0xotherclimate", new OwnedDevice(Other, OtherClimateId, "climate"));
        owned.Own("0xownedlock", new OwnedDevice(Me, OwnedLockId, "lock"));
        var singleton = new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance);
        var wrapper = new PluginScopedDeviceStateFeed(Me, PluginDeviceTypeScope.FromNames(["Climate"]), index, singleton, NullLogger.Instance);
        var delivered = new FeedRecorder<DeviceStateSnapshot>();
        wrapper.Subscribe(delivered.Handler);

        await singleton.PublishAsync(Snap(OtherLockId, "0xotherclimate"), CancellationToken.None);
        await singleton.PublishAsync(Snap(OtherClimateId, "0xunknown"), CancellationToken.None);
        await singleton.PublishAsync(Snap(OwnedLockId, "0xownedlock"), CancellationToken.None);

        (await delivered.WaitForAsync(1)).Select(s => s.LogicalDeviceId).Should().Equal(
            new[] { OwnedLockId }, "the other-device gate reads the type of that device's own source");
    }

    [Fact]
    public async Task Shared_external_id_is_owned_only_on_the_matching_logical_device()
    {
        var owned = new FakeDeviceView();
        var index = owned.Index;
        owned.Own("1", new OwnedDevice(Me, OwnedLockId, "lock"));
        owned.Own("1", new OwnedDevice(Other, OtherClimateId, "lock"));
        var singleton = new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance);
        var first = new PluginScopedDeviceStateFeed(Me, PluginDeviceTypeScope.FromNames(["Climate"]), index, singleton, NullLogger.Instance);
        var second = new PluginScopedDeviceStateFeed(Other, PluginDeviceTypeScope.FromNames(["Climate"]), index, singleton, NullLogger.Instance);
        var firstDelivered = new FeedRecorder<DeviceStateSnapshot>();
        var secondDelivered = new FeedRecorder<DeviceStateSnapshot>();
        first.Subscribe(firstDelivered.Handler);
        second.Subscribe(secondDelivered.Handler);

        await singleton.PublishAsync(Snap(OwnedLockId, "1"), CancellationToken.None);
        await singleton.PublishAsync(Snap(OtherClimateId, "1"), CancellationToken.None);
        await singleton.PublishAsync(Snap(OwnedLockId, "1"), CancellationToken.None);
        await singleton.PublishAsync(Snap(OtherClimateId, "1"), CancellationToken.None);

        (await firstDelivered.WaitForAsync(2)).Select(s => s.LogicalDeviceId).Should().Equal(OwnedLockId, OwnedLockId);
        (await secondDelivered.WaitForAsync(2)).Select(s => s.LogicalDeviceId).Should().Equal(OtherClimateId, OtherClimateId);
    }

    [Fact]
    public async Task Dispose_releases_a_handler_the_plugin_did_not_unsubscribe()
    {
        var owned = new FakeDeviceView();
        var index = owned.Index;
        owned.Own("0xownedlock", new OwnedDevice(Me, OwnedLockId, "lock"));
        var singleton = new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance);
        var wrapper = new PluginScopedDeviceStateFeed(Me, PluginDeviceTypeScope.AllTypes, index, singleton, NullLogger.Instance);
        using var sentinel = new PluginScopedDeviceStateFeed(Other, PluginDeviceTypeScope.AllTypes, index, singleton, NullLogger.Instance);
        var calls = 0;
        wrapper.Subscribe((_, _) => { Interlocked.Increment(ref calls); return Task.CompletedTask; });
        var seen = new FeedRecorder<DeviceStateSnapshot>();
        sentinel.Subscribe(seen.Handler);

        wrapper.Dispose();
        await singleton.PublishAsync(Snap(OwnedLockId, "0xownedlock"), CancellationToken.None);
        await seen.WaitForAsync(1);

        Volatile.Read(ref calls).Should().Be(0);
    }

    [Fact]
    public void Dispose_releases_the_singleton_reference_to_the_handler_target()
    {
        var singleton = new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance);
        var wrapper = new PluginScopedDeviceStateFeed(Me, PluginDeviceTypeScope.AllTypes, new FakeDeviceView().Index, singleton, NullLogger.Instance);
        var weakTarget = SubscribeAndDispose(wrapper);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        weakTarget.IsAlive.Should().BeFalse();
    }

    [Fact]
    public async Task Dispose_waits_for_an_in_progress_subscribe_then_unsubscribes_its_relay()
    {
        var inner = Substitute.For<IDeviceStateFeed>();
        var entered = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        inner.When(feed => feed.Subscribe(Arg.Any<Func<DeviceStateSnapshot, CancellationToken, Task>>()))
            .Do(_ => { entered.Set(); release.Wait(); });
        var wrapper = new PluginScopedDeviceStateFeed(Me, PluginDeviceTypeScope.AllTypes, new FakeDeviceView().Index, inner, NullLogger.Instance);
        Func<DeviceStateSnapshot, CancellationToken, Task> handler = (_, _) => Task.CompletedTask;

        var subscribe = Task.Run(() => wrapper.Subscribe(handler));
        entered.Wait();
        var dispose = Task.Run(wrapper.Dispose);
        dispose.IsCompleted.Should().BeFalse();
        release.Set();
        await Task.WhenAll(subscribe, dispose);

        inner.Received(1).Unsubscribe(Arg.Any<Func<DeviceStateSnapshot, CancellationToken, Task>>());
        wrapper.PendingSubscriptions.Should().Be(0);
    }

    private static WeakReference SubscribeAndDispose(PluginScopedDeviceStateFeed wrapper)
    {
        var target = new HandlerTarget();
        var reference = new WeakReference(target);
        wrapper.Subscribe(HandlerTarget.Handle);
        wrapper.Dispose();
        return reference;
    }

    private sealed class HandlerTarget
    {
        public static Task Handle(DeviceStateSnapshot snapshot, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
