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

    [Fact]
    public void The_facade_names_are_distinct()
    {
        var names = typeof(HostFacades).GetFields().Select(field => field.GetRawConstantValue()).ToList();

        names.Should().OnlyHaveUniqueItems();
    }

    private static CacheSetRequest RoundTrip(CacheSetRequest request) =>
        JsonSerializer.Deserialize(
            JsonSerializer.Serialize(request, PoolPluginJson.Default.CacheSetRequest),
            PoolPluginJson.Default.CacheSetRequest)!;

    private static JsonElement Element(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static Dictionary<string, (object Value, JsonTypeInfo Info)> Entries()
    {
        var entries = new Dictionary<string, (object, JsonTypeInfo)>();
        var json = PoolPluginJson.Default;
        void Add<T>(T value, JsonTypeInfo<T> info) where T : notnull => entries[typeof(T).Name] = (value, info);

        Add(new DevicesVisibleRequest(InstanceId, DeviceId), json.DevicesVisibleRequest);
        Add(new DevicesDetailsRequest(InstanceId, DeviceId, [DeviceId, InstanceId]), json.DevicesDetailsRequest);
        Add(new DeviceListResponse(Element("""[{"id":"a"}]""")), json.DeviceListResponse);
        Add(new DevicesGetRequest(InstanceId, DeviceId), json.DevicesGetRequest);
        Add(new DeviceResponse(Element("""{"id":"a"}""")), json.DeviceResponse);
        Add(new DeviceMetadataGetRequest(InstanceId, DeviceId), json.DeviceMetadataGetRequest);
        Add(new DeviceMetadataResponse(Element("""{"note":"x"}""")), json.DeviceMetadataResponse);
        Add(new DeviceMetadataSetRequest(InstanceId, DeviceId, Element("""{"note":"x"}""")), json.DeviceMetadataSetRequest);
        Add(new DeviceMetadataDeleteRequest(InstanceId, DeviceId), json.DeviceMetadataDeleteRequest);
        Add(new DeviceMetadataAllResponse(new Dictionary<Guid, JsonElement?> { [DeviceId] = Element("""{"n":1}"""), [InstanceId] = null }), json.DeviceMetadataAllResponse);
        Add(new DevicesCommandRequest(InstanceId, DeviceId, DeviceId, Element("""{"values":[]}""")), json.DevicesCommandRequest);
        Add(new DevicesRawPropertiesRequest(InstanceId, DeviceId, new Dictionary<string, JsonElement> { ["a"] = Element("1"), ["b"] = Element("\"s\"") }), json.DevicesRawPropertiesRequest);
        Add(new DeviceCommandAnswer(Element("""{"ok":true}""")), json.DeviceCommandAnswer);
        Add(new DevicesContributeEventRequest(InstanceId, DeviceId, new Reeve.Contracts.DeviceEventOccurredEvent(DeviceId, "press", new Reeve.Contracts.DeviceEventPayload(ButtonIndex: 2), At), At), json.DevicesContributeEventRequest);
        Add(new ContributeEventResponse(true), json.ContributeEventResponse);
        Add(new SceneListResponse(Element("""[{"id":"s"}]""")), json.SceneListResponse);
        Add(new ScenesActivateRequest(InstanceId, DeviceId), json.ScenesActivateRequest);
        Add(new SettingsConfigGetRequest(InstanceId, DeviceId), json.SettingsConfigGetRequest);
        Add(new SettingsConfigDeleteRequest(InstanceId, DeviceId), json.SettingsConfigDeleteRequest);
        Add(new SettingsConfigResponse(new Dictionary<string, string> { ["a"] = "b" }), json.SettingsConfigResponse);
        Add(new SettingsConfigSaveRequest(InstanceId, DeviceId, new Dictionary<string, string> { ["a"] = "b" }, ["a"], At), json.SettingsConfigSaveRequest);
        Add(new SettingsValueGetRequest(InstanceId, "key", "setting"), json.SettingsValueGetRequest);
        Add(new SettingsValueResponse(Element("3")), json.SettingsValueResponse);
        Add(new SettingsValueSaveRequest(InstanceId, "key", "setting", Element("\"v\""), At), json.SettingsValueSaveRequest);
        Add(new OAuthTokensGetRequest(InstanceId, DeviceId), json.OAuthTokensGetRequest);
        Add(new OAuthTokensResponse(new OAuthClientTokenSet("a", "r", At, "read write")), json.OAuthTokensResponse);
        Add(new OAuthTokensResponse(null), json.OAuthTokensResponse);
        Add(new OAuthRefreshContextSetRequest(InstanceId, new OAuthRefreshContext("https://t.example/token", "id", "secret")), json.OAuthRefreshContextSetRequest);
        Add(new CacheGetRequest(InstanceId, "k"), json.CacheGetRequest);
        Add(new CacheValueResponse("v"), json.CacheValueResponse);
        Add(new CacheSetRequest(InstanceId, "k", "v", 1500), json.CacheSetRequest);
        Add(new CacheTrySetResponse(true), json.CacheTrySetResponse);
        Add(new CacheRemoveRequest(InstanceId, "k"), json.CacheRemoveRequest);
        Add(new PushListRequest(InstanceId, DeviceId), json.PushListRequest);
        Add(new PushDeviceListResponse([]), json.PushDeviceListResponse);
        Add(new PushDeleteRequest(InstanceId, DeviceId), json.PushDeleteRequest);
        Add(new WorkloadsSendRequest(InstanceId, "w", Element("""{"c":1}""")), json.WorkloadsSendRequest);
        Add(new WorkloadsSendAwaitRequest(InstanceId, "w", Element("""{"c":1}"""), 5000), json.WorkloadsSendAwaitRequest);
        Add(new WorkloadAwaitResponse(WorkloadCommandAwaitOutcome.Completed, Element("""{"r":1}""")), json.WorkloadAwaitResponse);
        Add(new WorkloadCommandDispatch(WorkloadCommandDispatchOutcome.NoTarget, 1, 2, 3), json.WorkloadCommandDispatch);
        Add(new WorkloadsOwnershipRequest(InstanceId, "w"), json.WorkloadsOwnershipRequest);
        Add(new WorkloadOwnershipResponse(WorkloadSessionOwnership.Local), json.WorkloadOwnershipResponse);
        Add(new WorkloadsEndpointRequest(InstanceId, "w"), json.WorkloadsEndpointRequest);
        Add(new WorkloadEndpointResponse("host.example"), json.WorkloadEndpointResponse);
        Add(new ObservationFreshness(ObservationAvailability.Unavailable, true, TimeSpan.FromSeconds(3), false), json.ObservationFreshness);
        Add(new ObservationFreshnessRequest(InstanceId, DeviceId), json.ObservationFreshnessRequest);
        Add(new ObservationCatchUpRequest(InstanceId, DeviceId, 2000), json.ObservationCatchUpRequest);
        Add(new ObservationCheckpointRequest(InstanceId, DeviceId), json.ObservationCheckpointRequest);
        Add(new PeerListResponse([new PeerPluginRef(DeviceId, "reeve.peer")]), json.PeerListResponse);
        Add(new PeerInvokeRequest(InstanceId, "reeve.peer", "{}", null, 1), json.PeerInvokeRequest);
        Add(new PeerInvokeResponse("done"), json.PeerInvokeResponse);
        Add(new PeerCallRequest(InstanceId, "reeve.caller", DeviceId, "{}", 2), json.PeerCallRequest);
        Add(new PeerCallResponse("done"), json.PeerCallResponse);
        return entries;
    }
}
