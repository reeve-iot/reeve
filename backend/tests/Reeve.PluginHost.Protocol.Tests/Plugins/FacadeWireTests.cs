using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests.Plugins;

public sealed class FacadeWireTests
{
    private static readonly Guid InstanceId = Guid.Parse("0b9f6c34-8e1a-4d52-a7c3-5e2d9b1f4a68");
    private static readonly Guid DeviceId = Guid.Parse("7c1d2e3f-4a5b-4c6d-8e7f-9a0b1c2d3e4f");
    private static readonly DateTimeOffset At = new(2026, 12, 2, 9, 15, 0, TimeSpan.Zero);

    public static TheoryData<string> Samples => new(Entries().Keys.OrderBy(name => name));

    [Theory]
    [MemberData(nameof(Samples))]
    public void Every_facade_record_survives_the_wire(string name)
    {
        var (value, info) = Entries()[name];

        var json = JsonSerializer.Serialize(value, info);
        var read = JsonSerializer.Deserialize(json, info);

        read.Should().NotBeNull();
        JsonSerializer.Serialize(read, info).Should().Be(json);
        AssertEveryMemberIsWritten(value, JsonDocument.Parse(json).RootElement, name);
    }

    [Fact]
    public void An_unknown_member_in_a_facade_request_is_refused()
    {
        var json = $$"""{"instanceId":"{{InstanceId}}","key":"k","extra":1}""";

        var read = () => JsonSerializer.Deserialize(json, PoolPluginJson.Default.CacheGetRequest);

        read.Should().Throw<JsonException>();
    }

    [Fact]
    public void A_ttl_of_null_and_a_ttl_of_zero_are_distinct_on_the_wire()
    {
        var forever = new CacheSetRequest(InstanceId, "k", "v", null);
        var immediate = new CacheSetRequest(InstanceId, "k", "v", 0);

        var readForever = RoundTrip(forever);
        var readImmediate = RoundTrip(immediate);

        readForever.TtlMs.Should().BeNull();
        readImmediate.TtlMs.Should().Be(0);
    }

    private static CacheSetRequest RoundTrip(CacheSetRequest request) =>
        JsonSerializer.Deserialize(
            JsonSerializer.Serialize(request, PoolPluginJson.Default.CacheSetRequest),
            PoolPluginJson.Default.CacheSetRequest)!;

    private static JsonElement Element(string json) => JsonDocument.Parse(json).RootElement.Clone();

    internal static Dictionary<string, (object Value, JsonTypeInfo Info)> Entries()
    {
        var entries = new Dictionary<string, (object, JsonTypeInfo)>();
        var json = PoolPluginJson.Default;
        void Add<T>(string label, T value, JsonTypeInfo<T> info) where T : notnull =>
            entries.Add($"{typeof(T).Name}/{label}", (value, info));

        var event_ = new Reeve.Contracts.DeviceEventOccurredEvent(
            DeviceId,
            "press",
            new Reeve.Contracts.DeviceEventPayload(2, 3, "scene", "raw", "person", "porch", 0.5, "chime")
            {
                EventId = "event-1",
                Plate = "AB12CDE",
                PlateScore = 0.75,
                SoundClass = "bark",
            },
            At);
        var push = new PushDeviceInfo { Id = DeviceId, Platform = "android", Token = "token" };

        Add("scoped", new DevicesVisibleRequest(InstanceId, DeviceId), json.DevicesVisibleRequest);
        Add("unscoped", new DevicesVisibleRequest(InstanceId, null), json.DevicesVisibleRequest);
        Add("populated", new DevicesDetailsRequest(InstanceId, DeviceId, [DeviceId, InstanceId]), json.DevicesDetailsRequest);
        Add("populated", new DeviceListResponse(Element("""[{"id":"a"}]""")), json.DeviceListResponse);
        Add("populated", new DevicesGetRequest(InstanceId, DeviceId), json.DevicesGetRequest);
        Add("found", new DeviceResponse(Element("""{"id":"a"}""")), json.DeviceResponse);
        Add("missing", new DeviceResponse(null), json.DeviceResponse);
        Add("populated", new DeviceMetadataGetRequest(InstanceId, DeviceId), json.DeviceMetadataGetRequest);
        Add("present", new DeviceMetadataResponse(Element("""{"note":"x"}""")), json.DeviceMetadataResponse);
        Add("absent", new DeviceMetadataResponse(null), json.DeviceMetadataResponse);
        Add("set", new DeviceMetadataSetRequest(InstanceId, DeviceId, Element("""{"note":"x"}""")), json.DeviceMetadataSetRequest);
        Add("clear", new DeviceMetadataSetRequest(InstanceId, DeviceId, null), json.DeviceMetadataSetRequest);
        Add("populated", new DeviceMetadataDeleteRequest(InstanceId, DeviceId), json.DeviceMetadataDeleteRequest);
        Add("populated", new DeviceMetadataAllRequest(InstanceId), json.DeviceMetadataAllRequest);
        Add("populated", new DeviceMetadataAllResponse(new Dictionary<Guid, JsonElement?> { [DeviceId] = Element("""{"n":1}"""), [InstanceId] = null }), json.DeviceMetadataAllResponse);
        Add("scoped", new DevicesCommandRequest(InstanceId, DeviceId, DeviceId, Element("""{"values":[]}""")), json.DevicesCommandRequest);
        Add("unscoped", new DevicesCommandRequest(InstanceId, null, DeviceId, Element("""{"values":[]}""")), json.DevicesCommandRequest);
        Add("populated", new DevicesRawPropertiesRequest(InstanceId, DeviceId, new Dictionary<string, JsonElement> { ["a"] = Element("1"), ["b"] = Element("\"s\"") }), json.DevicesRawPropertiesRequest);
        Add("populated", new DeviceCommandAnswer(Element("""{"ok":true}""")), json.DeviceCommandAnswer);
        Add("observed", new DevicesContributeEventRequest(InstanceId, DeviceId, event_, At), json.DevicesContributeEventRequest);
        Add("unobserved", new DevicesContributeEventRequest(InstanceId, DeviceId, event_, null), json.DevicesContributeEventRequest);
        Add("populated", new ContributeEventResponse(true), json.ContributeEventResponse);
        Add("populated", new SceneListResponse(Element("""[{"id":"s"}]""")), json.SceneListResponse);
        Add("populated", new ScenesActivateRequest(InstanceId, DeviceId), json.ScenesActivateRequest);
        Add("populated", new SettingsConfigGetRequest(InstanceId, DeviceId), json.SettingsConfigGetRequest);
        Add("populated", new SettingsConfigDeleteRequest(InstanceId, DeviceId), json.SettingsConfigDeleteRequest);
        Add("populated", new SettingsConfigResponse(new Dictionary<string, string> { ["a"] = "b" }), json.SettingsConfigResponse);
        Add("sensitive", new SettingsConfigSaveRequest(InstanceId, DeviceId, new Dictionary<string, string> { ["a"] = "b" }, ["a"], At), json.SettingsConfigSaveRequest);
        Add("plain", new SettingsConfigSaveRequest(InstanceId, DeviceId, new Dictionary<string, string> { ["a"] = "b" }, null, At), json.SettingsConfigSaveRequest);
        Add("populated", new SettingsValueGetRequest(InstanceId, "key", "setting"), json.SettingsValueGetRequest);
        Add("present", new SettingsValueResponse(Element("3")), json.SettingsValueResponse);
        Add("absent", new SettingsValueResponse(null), json.SettingsValueResponse);
        Add("populated", new SettingsValueSaveRequest(InstanceId, "key", "setting", Element("\"v\""), At), json.SettingsValueSaveRequest);
        Add("populated", new OAuthTokensGetRequest(InstanceId, DeviceId), json.OAuthTokensGetRequest);
        Add("refreshable", new OAuthTokensResponse(new OAuthClientTokenSet("a", "r", At, "read write")), json.OAuthTokensResponse);
        Add("not-refreshable", new OAuthTokensResponse(new OAuthClientTokenSet("a", null, At, "read write")), json.OAuthTokensResponse);
        Add("none", new OAuthTokensResponse(null), json.OAuthTokensResponse);
        Add("populated", new OAuthRefreshContextSetRequest(InstanceId, new OAuthRefreshContext("https://t.example/token", "id", "secret")), json.OAuthRefreshContextSetRequest);
        Add("populated", new CacheGetRequest(InstanceId, "k"), json.CacheGetRequest);
        Add("hit", new CacheValueResponse("v"), json.CacheValueResponse);
        Add("miss", new CacheValueResponse(null), json.CacheValueResponse);
        Add("ttl", new CacheSetRequest(InstanceId, "k", "v", 1500), json.CacheSetRequest);
        Add("no-ttl", new CacheSetRequest(InstanceId, "k", "v", null), json.CacheSetRequest);
        Add("populated", new CacheTrySetResponse(true), json.CacheTrySetResponse);
        Add("populated", new CacheRemoveRequest(InstanceId, "k"), json.CacheRemoveRequest);
        Add("populated", new PushListRequest(InstanceId, DeviceId), json.PushListRequest);
        Add("populated", new PushDeviceListResponse([push, new PushDeviceInfo { Id = InstanceId, Platform = "ios", Token = "other" }]), json.PushDeviceListResponse);
        Add("empty", new PushDeviceListResponse([]), json.PushDeviceListResponse);
        Add("populated", new PushDeleteRequest(InstanceId, DeviceId), json.PushDeleteRequest);
        Add("populated", new WorkloadsSendRequest(InstanceId, "w", Element("""{"c":1}""")), json.WorkloadsSendRequest);
        Add("populated", new WorkloadsSendAwaitRequest(InstanceId, "w", Element("""{"c":1}"""), 5000), json.WorkloadsSendAwaitRequest);
        Add("completed", new WorkloadAwaitResponse(WorkloadCommandAwaitOutcome.Completed, Element("""{"r":1}""")), json.WorkloadAwaitResponse);
        Add("timeout", new WorkloadAwaitResponse(WorkloadCommandAwaitOutcome.Timeout, null), json.WorkloadAwaitResponse);
        Add("populated", new WorkloadCommandDispatch(WorkloadCommandDispatchOutcome.NoTarget, 1, 2, 3), json.WorkloadCommandDispatch);
        Add("populated", new WorkloadsOwnershipRequest(InstanceId, "w"), json.WorkloadsOwnershipRequest);
        Add("populated", new WorkloadOwnershipResponse(WorkloadSessionOwnership.Local), json.WorkloadOwnershipResponse);
        Add("populated", new WorkloadsEndpointRequest(InstanceId, "w"), json.WorkloadsEndpointRequest);
        Add("present", new WorkloadEndpointResponse("host.example"), json.WorkloadEndpointResponse);
        Add("absent", new WorkloadEndpointResponse(null), json.WorkloadEndpointResponse);
        Add("behind", new ObservationFreshness(ObservationAvailability.Unavailable, true, TimeSpan.FromSeconds(3), true), json.ObservationFreshness);
        Add("local", new ObservationFreshness(ObservationAvailability.Unavailable, false, null, false), json.ObservationFreshness);
        Add("populated", new ObservationFreshnessRequest(InstanceId, DeviceId), json.ObservationFreshnessRequest);
        Add("populated", new ObservationCatchUpRequest(InstanceId, DeviceId, 2000), json.ObservationCatchUpRequest);
        Add("populated", new ObservationCheckpointRequest(InstanceId, DeviceId), json.ObservationCheckpointRequest);
        Add("populated", new PeerListResponse([new PeerPluginRef(DeviceId, "reeve.peer")]), json.PeerListResponse);
        Add("targeted", new PeerInvokeRequest(InstanceId, "reeve.peer", "{}", DeviceId, 1), json.PeerInvokeRequest);
        Add("untargeted", new PeerInvokeRequest(InstanceId, "reeve.peer", "{}", null, 1), json.PeerInvokeRequest);
        Add("populated", new PeerInvokeResponse("done"), json.PeerInvokeResponse);
        Add("populated", new PeerCallRequest(InstanceId, "reeve.caller", DeviceId, "{}", 2), json.PeerCallRequest);
        Add("populated", new PeerCallResponse("done"), json.PeerCallResponse);
        return entries;
    }

    private static void AssertEveryMemberIsWritten(object? value, JsonElement written, string path)
    {
        if (value is null || value is JsonElement || value is string || value.GetType().IsPrimitive || value.GetType().IsEnum
            || value is Guid || value is DateTimeOffset || value is TimeSpan || value is decimal)
        {
            return;
        }

        if (value is System.Collections.IDictionary dictionary)
        {
            written.ValueKind.Should().Be(JsonValueKind.Object, path);
            foreach (System.Collections.DictionaryEntry entry in dictionary)
            {
                var key = entry.Key.ToString()!;
                written.TryGetProperty(key, out var member).Should().BeTrue($"{path}[{key}] must be written");
                AssertEveryMemberIsWritten(entry.Value, member, $"{path}[{key}]");
            }

            return;
        }

        if (value is System.Collections.IEnumerable items)
        {
            written.ValueKind.Should().Be(JsonValueKind.Array, path);
            var index = 0;
            foreach (var item in items)
            {
                AssertEveryMemberIsWritten(item, written[index], $"{path}[{index}]");
                index++;
            }

            written.GetArrayLength().Should().Be(index, path);
            return;
        }

        foreach (var property in value.GetType().GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
        {
            if (property.GetIndexParameters().Length > 0)
            {
                continue;
            }

            var name = JsonNamingPolicy.CamelCase.ConvertName(property.Name);
            written.TryGetProperty(name, out var member).Should().BeTrue($"{path}.{name} must be written");
            AssertEveryMemberIsWritten(property.GetValue(value), member, $"{path}.{name}");
        }
    }
}
