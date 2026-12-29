using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class InfrastructureTypedDeviceStateFeedCanonicalTests
{
    private static readonly TypedDeviceSnapshot Snapshot = new(
        Guid.NewGuid(), "src", "Light", Online: true, new Dictionary<string, JsonElement>(), DateTimeOffset.UnixEpoch);

    [Fact]
    public async Task A_publish_with_a_canonical_map_reaches_plugin_handlers_and_canonical_handlers()
    {
        var feed = new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance);
        var plugin = new List<TypedDeviceSnapshot>();
        var canonical = new List<IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>>();
        feed.Subscribe((snapshot, _) => { plugin.Add(snapshot); return Task.CompletedTask; });
        feed.SubscribeCanonical((_, map, _, _) => { canonical.Add(map); return Task.CompletedTask; });

        var map = new Dictionary<string, CanonicalCapabilityStateValue?>
        {
            ["light.isOn"] = new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: true),
        };
        var stamp = new InfrastructureTypedDeviceStateFeed.CanonicalStateStamp(Guid.NewGuid(), 1, []);
        await feed.PublishAsync(Snapshot, map, stamp, CancellationToken.None);

        plugin.Should().ContainSingle();
        canonical.Should().ContainSingle().Which.Should().BeSameAs(map);
    }

    [Fact]
    public async Task A_publish_without_a_map_does_not_reach_canonical_handlers_and_an_unsubscribed_one_stays_silent()
    {
        var feed = new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance);
        var calls = 0;
        InfrastructureTypedDeviceStateFeed.CanonicalStateHandler handler = (_, _, _, _) => { calls++; return Task.CompletedTask; };
        feed.SubscribeCanonical(handler);

        await feed.PublishAsync(Snapshot, CancellationToken.None);
        calls.Should().Be(0);

        feed.UnsubscribeCanonical(handler);
        await feed.PublishAsync(Snapshot, new Dictionary<string, CanonicalCapabilityStateValue?>(), new(Guid.NewGuid(), 1, []), CancellationToken.None);
        calls.Should().Be(0);
    }

    [Fact]
    public async Task A_canonical_handler_that_throws_does_not_stop_the_others()
    {
        var feed = new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance);
        var reached = false;
        feed.SubscribeCanonical((_, _, _, _) => throw new InvalidOperationException("boom"));
        feed.SubscribeCanonical((_, _, _, _) => { reached = true; return Task.CompletedTask; });

        await feed.PublishAsync(Snapshot, new Dictionary<string, CanonicalCapabilityStateValue?>(), new(Guid.NewGuid(), 1, []), CancellationToken.None);

        reached.Should().BeTrue();
    }
}
