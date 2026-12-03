using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests.Plugins;

public sealed class FeedWireTests
{
    private static readonly Guid InstanceId = Guid.Parse("0b9f6c34-8e1a-4d52-a7c3-5e2d9b1f4a68");
    private static readonly Guid SubscriptionId = Guid.Parse("7c1d2e3f-4a5b-4c6d-8e7f-9a0b1c2d3e4f");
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
        var request = new TypedDeliveryRequest(InstanceId, SubscriptionId, new TypedSnapshotWire(DeviceId, "0xabc", "lock", true, properties, At));

        var json = JsonSerializer.Serialize(request, PoolFeedJson.Default.TypedDeliveryRequest);
        var read = JsonSerializer.Deserialize(json, PoolFeedJson.Default.TypedDeliveryRequest)!;

        read.Snapshot.Properties.Keys.Should().BeEquivalentTo(properties.Keys);
        foreach (var (key, value) in properties)
        {
            read.Snapshot.Properties[key].GetRawText().Should().Be(value.GetRawText());
        }
    }

    [Fact]
    public void The_kind_travels_as_its_name()
    {
        var json = JsonSerializer.Serialize(new FeedSubscribeRequest(InstanceId, SubscriptionId, FeedKind.Typed), PoolFeedJson.Default.FeedSubscribeRequest);

        using var document = JsonDocument.Parse(json);
        document.RootElement.GetProperty("kind").GetString().Should().Be("Typed");
    }

    [Fact]
    public void An_unknown_kind_is_refused()
    {
        var json = $$"""{"instanceId":"{{InstanceId}}","subscriptionId":"{{SubscriptionId}}","kind":"other"}""";

        var read = () => JsonSerializer.Deserialize(json, PoolFeedJson.Default.FeedSubscribeRequest);

        read.Should().Throw<JsonException>();
    }

    [Theory]
    [InlineData("0")]
    [InlineData("1")]
    [InlineData("7")]
    [InlineData("\"1\"")]
    public void A_number_for_a_feed_kind_is_refused(string kind)
    {
        var json = $$"""{"instanceId":"{{InstanceId}}","subscriptionId":"{{SubscriptionId}}","kind":{{kind}}}""";

        var read = () => JsonSerializer.Deserialize(json, PoolFeedJson.Default.FeedSubscribeRequest);

        read.Should().Throw<JsonException>();
    }

    [Fact]
    public void An_unknown_member_is_refused()
    {
        var json = $$"""{"instanceId":"{{InstanceId}}","subscriptionId":"{{SubscriptionId}}","extra":1}""";

        var read = () => JsonSerializer.Deserialize(json, PoolFeedJson.Default.FeedUnsubscribeRequest);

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
        var typed = new TypedSnapshotWire(DeviceId, "0xabc", "lock", true, new Dictionary<string, JsonElement> { ["locked"] = JsonSerializer.SerializeToElement(true) }, At);
        var empty = new TypedSnapshotWire(DeviceId, "0xabc", "sensor", false, new Dictionary<string, JsonElement>(), At);

        Add("state", new FeedSubscribeRequest(InstanceId, SubscriptionId, FeedKind.State), json.FeedSubscribeRequest);
        Add("typed", new FeedSubscribeRequest(InstanceId, SubscriptionId, FeedKind.Typed), json.FeedSubscribeRequest);
        Add("unsubscribe", new FeedUnsubscribeRequest(InstanceId, SubscriptionId), json.FeedUnsubscribeRequest);
        Add("state", state, json.StateSnapshotWire);
        Add("bare", bare, json.StateSnapshotWire);
        Add("typed", typed, json.TypedSnapshotWire);
        Add("empty", empty, json.TypedSnapshotWire);
        Add("state", new StateDeliveryRequest(InstanceId, SubscriptionId, state), json.StateDeliveryRequest);
        Add("typed", new TypedDeliveryRequest(InstanceId, SubscriptionId, typed), json.TypedDeliveryRequest);
        Add("known", new FeedDeliveryResponse(true), json.FeedDeliveryResponse);
        Add("unknown", new FeedDeliveryResponse(false), json.FeedDeliveryResponse);
        return entries;
    }
}
