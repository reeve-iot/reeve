using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests.Plugins;

public sealed class FeedWireTests
{
    private static readonly Guid DeviceId = Guid.Parse("2d4f6a81-3b5c-4e7d-9f01-a2b3c4d5e6f7");
    private static readonly DateTimeOffset At = new(2026, 12, 2, 9, 15, 0, TimeSpan.Zero);

    public static TheoryData<string> Samples => new(Entries().Keys.OrderBy(name => name));

    [Theory]
    [MemberData(nameof(Samples))]
    public void Every_feed_record_survives_the_wire(string name)
    {
        var (value, info) = Entries()[name];

        var json = JsonSerializer.Serialize(value, info);
        var read = JsonSerializer.Deserialize(json, info);

        read.Should().NotBeNull();
        JsonSerializer.Serialize(read, info).Should().Be(json);
    }

    [Fact]
    public void A_typed_snapshot_keeps_its_property_values_as_json()
    {
        using var document = JsonDocument.Parse("""{"on":true,"level":42.5,"label":"kitchen","nested":{"a":[1,2,3]},"nothing":null}""");
        var properties = document.RootElement.EnumerateObject().ToDictionary(property => property.Name, property => property.Value.Clone());
        var snapshot = new TypedSnapshotWire(DeviceId, "0xabc", "lock", true, properties, At, DeviceId, 4);

        var json = JsonSerializer.Serialize(snapshot, PoolFeedJson.Default.TypedSnapshotWire);
        var read = JsonSerializer.Deserialize(json, PoolFeedJson.Default.TypedSnapshotWire)!;

        read.Properties.Keys.Should().BeEquivalentTo(properties.Keys);
        foreach (var (key, value) in properties)
        {
            read.Properties[key].GetRawText().Should().Be(value.GetRawText());
        }
    }

    [Fact]
    public void An_unknown_member_is_refused()
    {
        var json = $$"""{"logicalDeviceId":"{{DeviceId}}","sourceId":"0xabc","capturedAtUtc":"2026-12-02T09:15:00+00:00","extra":1}""";

        var read = () => JsonSerializer.Deserialize(json, PoolFeedJson.Default.StateSnapshotWire);

        read.Should().Throw<JsonException>();
    }

    internal static Dictionary<string, (object Value, JsonTypeInfo Info)> Entries()
    {
        var entries = new Dictionary<string, (object, JsonTypeInfo)>();
        var json = PoolFeedJson.Default;
        void Add<T>(string label, T value, JsonTypeInfo<T> info) where T : notnull =>
            entries.Add($"{typeof(T).Name}/{label}", (value, info));

        var state = new StateSnapshotWire(DeviceId, "0xabc", """{"on":true}""", At, At.AddSeconds(-2), new Dictionary<string, string?> { ["on"] = "true", ["level"] = null });
        var bare = new StateSnapshotWire(DeviceId, "0xabc", null, At, null, null);
        var typed = new TypedSnapshotWire(DeviceId, "0xabc", "lock", true, new Dictionary<string, JsonElement> { ["locked"] = JsonSerializer.SerializeToElement(true) }, At, DeviceId, 4);
        var empty = new TypedSnapshotWire(DeviceId, "0xabc", "sensor", false, new Dictionary<string, JsonElement>(), At, DeviceId, 0);

        Add("state", state, json.StateSnapshotWire);
        Add("bare", bare, json.StateSnapshotWire);
        Add("typed", typed, json.TypedSnapshotWire);
        Add("empty", empty, json.TypedSnapshotWire);
        return entries;
    }
}
