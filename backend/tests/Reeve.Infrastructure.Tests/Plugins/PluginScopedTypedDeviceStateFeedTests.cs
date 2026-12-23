using System.Collections.Generic;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginScopedTypedDeviceStateFeedTests
{
    private static readonly Guid Me = Guid.Parse("00000000-0000-0000-0000-0000000000a1");
    private static readonly Guid Other = Guid.Parse("00000000-0000-0000-0000-0000000000a2");
    private static readonly Guid OwnedLockId = Guid.Parse("00000000-0000-0000-0000-0000000000d1");
    private static readonly Guid OtherClimateId = Guid.Parse("00000000-0000-0000-0000-0000000000d2");
    private static readonly Guid OtherLockId = Guid.Parse("00000000-0000-0000-0000-0000000000d3");

    private static TypedDeviceSnapshot Snap(Guid logicalId, string externalId, string type) =>
        new(logicalId, externalId, type, true, new Dictionary<string, System.Text.Json.JsonElement>(), DateTimeOffset.UtcNow);

    private static (PluginScopedTypedDeviceStateFeed Wrapper, InfrastructureTypedDeviceStateFeed Singleton, PluginDeviceOwnershipIndex Index) Build(PluginDeviceTypeScope scope)
    {
        var owned = new FakeDeviceView();
        var index = owned.Index;
        owned.Own("0xownedlock", new OwnedDevice(Me, OwnedLockId, "lock"));
        owned.Own("0xotherclimate", new OwnedDevice(Other, OtherClimateId, "climate"));
        owned.Own("0xotherlock", new OwnedDevice(Other, OtherLockId, "lock"));
        var singleton = new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance);
        var wrapper = new PluginScopedTypedDeviceStateFeed(Me, scope, index, singleton, NullLogger.Instance);
        return (wrapper, singleton, index);
    }

    [Fact]
    public async Task Relays_own_and_allowed_other_snapshots_filters_disallowed_other()
    {
        var (wrapper, singleton, _) = Build(PluginDeviceTypeScope.FromNames(["Climate"]));
        var delivered = new FeedRecorder<TypedDeviceSnapshot>();
        wrapper.Subscribe(delivered.Handler);

        await singleton.PublishAsync(Snap(OtherLockId, "0xotherlock", "lock"), CancellationToken.None);
        await singleton.PublishAsync(Snap(OwnedLockId, "0xownedlock", "lock"), CancellationToken.None);
        await singleton.PublishAsync(Snap(OtherClimateId, "0xotherclimate", "climate"), CancellationToken.None);

        (await delivered.WaitForAsync(2)).Select(s => s.LogicalDeviceId).Should().Equal(OwnedLockId, OtherClimateId);
    }

    [Fact]
    public async Task Shared_external_id_is_owned_only_on_the_matching_logical_device()
    {
        var owned = new FakeDeviceView();
        var index = owned.Index;
        owned.Own("1", new OwnedDevice(Me, OwnedLockId, "lock"));
        owned.Own("1", new OwnedDevice(Other, OtherClimateId, "lock"));
        var singleton = new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance);
        var first = new PluginScopedTypedDeviceStateFeed(Me, PluginDeviceTypeScope.FromNames(["Climate"]), index, singleton, NullLogger.Instance);
        var second = new PluginScopedTypedDeviceStateFeed(Other, PluginDeviceTypeScope.FromNames(["Climate"]), index, singleton, NullLogger.Instance);
        var firstDelivered = new FeedRecorder<TypedDeviceSnapshot>();
        var secondDelivered = new FeedRecorder<TypedDeviceSnapshot>();
        first.Subscribe(firstDelivered.Handler);
        second.Subscribe(secondDelivered.Handler);

        await singleton.PublishAsync(Snap(OwnedLockId, "1", "lock"), CancellationToken.None);
        await singleton.PublishAsync(Snap(OtherClimateId, "1", "lock"), CancellationToken.None);
        await singleton.PublishAsync(Snap(OwnedLockId, "1", "lock"), CancellationToken.None);
        await singleton.PublishAsync(Snap(OtherClimateId, "1", "lock"), CancellationToken.None);

        (await firstDelivered.WaitForAsync(2)).Select(s => s.LogicalDeviceId).Should().Equal(OwnedLockId, OwnedLockId);
        (await secondDelivered.WaitForAsync(2)).Select(s => s.LogicalDeviceId).Should().Equal(OtherClimateId, OtherClimateId);
    }

    [Fact]
    public async Task Unsubscribe_stops_delivery()
    {
        var (wrapper, singleton, _) = Build(PluginDeviceTypeScope.AllTypes);
        var count = 0;
        Func<TypedDeviceSnapshot, CancellationToken, Task> handler = (_, _) => { Interlocked.Increment(ref count); return Task.CompletedTask; };
        var seen = new FeedRecorder<TypedDeviceSnapshot>();
        wrapper.Subscribe(handler);
        wrapper.Subscribe(seen.Handler);
        wrapper.Unsubscribe(handler);
        await singleton.PublishAsync(Snap(OwnedLockId, "0xownedlock", "lock"), CancellationToken.None);
        await seen.WaitForAsync(1);
        Volatile.Read(ref count).Should().Be(0);
    }

    [Fact]
    public async Task Dispose_releases_a_handler_the_plugin_did_not_unsubscribe()
    {
        var (wrapper, singleton, index) = Build(PluginDeviceTypeScope.AllTypes);
        using var sentinel = new PluginScopedTypedDeviceStateFeed(Me, PluginDeviceTypeScope.AllTypes, index, singleton, NullLogger.Instance);
        var count = 0;
        wrapper.Subscribe((_, _) => { Interlocked.Increment(ref count); return Task.CompletedTask; });
        var seen = new FeedRecorder<TypedDeviceSnapshot>();
        sentinel.Subscribe(seen.Handler);

        wrapper.Dispose();
        await singleton.PublishAsync(Snap(OwnedLockId, "0xownedlock", "lock"), CancellationToken.None);
        await seen.WaitForAsync(1);

        Volatile.Read(ref count).Should().Be(0);
    }

    [Fact]
    public async Task Dispose_waits_for_an_in_progress_subscribe_then_unsubscribes_its_relay()
    {
        var inner = Substitute.For<ITypedDeviceStateFeed>();
        var entered = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        inner.When(feed => feed.Subscribe(Arg.Any<Func<TypedDeviceSnapshot, CancellationToken, Task>>()))
            .Do(_ => { entered.Set(); release.Wait(); });
        var wrapper = new PluginScopedTypedDeviceStateFeed(Me, PluginDeviceTypeScope.AllTypes,
            new FakeDeviceView().Index, inner, NullLogger.Instance);
        Func<TypedDeviceSnapshot, CancellationToken, Task> handler = (_, _) => Task.CompletedTask;

        var subscribe = Task.Run(() => wrapper.Subscribe(handler));
        entered.Wait();
        var dispose = Task.Run(wrapper.Dispose);
        dispose.IsCompleted.Should().BeFalse();
        release.Set();
        await Task.WhenAll(subscribe, dispose);

        inner.Received(1).Unsubscribe(Arg.Any<Func<TypedDeviceSnapshot, CancellationToken, Task>>());
        wrapper.PendingSubscriptions.Should().Be(0);
    }
}
