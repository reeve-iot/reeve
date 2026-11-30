using System;
using AwesomeAssertions;
using Reeve.Domain.Entities;
using Xunit;

namespace Reeve.Infrastructure.Tests.Discovery;

public sealed class NodeHardwareInventoryItemTests
{
    private static readonly DateTimeOffset T0 = new(2026, 7, 14, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset T1 = T0.AddMinutes(5);

    private static NodeHardwareInventoryItem New() => new(
        id: Guid.NewGuid(),
        nodeName: "node-1",
        deviceKind: "usb-serial",
        devicePath: "/dev/serial/by-id/usb-x",
        label: "Vendor Product",
        attributesJson: "{\"vendor\":\"10c4\"}",
        firstSeenUtc: T0,
        lastSeenUtc: T0);

    [Fact]
    public void UpdateSeen_advances_last_seen_and_keeps_first_seen_and_identity()
    {
        var item = New();
        var id = item.Id;

        item.UpdateSeen(T1, label: "Vendor Product v2", attributesJson: "{\"vendor\":\"10c4\",\"product\":\"ea60\"}");

        item.Id.Should().Be(id, "an idempotent re-observation must not change identity");
        item.FirstSeenUtc.Should().Be(T0, "first-seen is stamped once");
        item.LastSeenUtc.Should().Be(T1);
        item.Label.Should().Be("Vendor Product v2");
        item.AttributesJson.Should().Contain("ea60");
    }

    [Fact]
    public void UpdateSeen_leaves_descriptive_fields_when_new_observation_omits_them()
    {
        var item = New();

        item.UpdateSeen(T1, label: null, attributesJson: null);

        item.LastSeenUtc.Should().Be(T1);
        item.Label.Should().Be("Vendor Product");
        item.AttributesJson.Should().Be("{\"vendor\":\"10c4\"}");
    }

    [Theory]
    [InlineData("", "usb-serial", "/dev/x")]
    [InlineData("node-1", "", "/dev/x")]
    [InlineData("node-1", "usb-serial", "")]
    public void Ctor_rejects_missing_required_fields(string node, string kind, string path)
    {
        var act = () => new NodeHardwareInventoryItem(Guid.NewGuid(), node, kind, path, null, null, T0, T0);

        act.Should().Throw<ArgumentException>();
    }
}
