using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests.Plugins;

public sealed class EgressWireTests
{
    private const string Secret = "s3cret-proxy-password";

    private static readonly Guid InstanceId = Guid.Parse("0b9f6c34-8e1a-4d52-a7c3-5e2d9b1f4a68");
    private static readonly DateTimeOffset At = new(2026, 12, 2, 9, 15, 0, TimeSpan.Zero);

    public static TheoryData<string> Samples => new(Entries().Keys.OrderBy(name => name));

    internal static PoolEgressSettings Settings() => new("127.0.0.1", 1080, "instance", Secret, 5000, 1048576);

    internal static ScopeGrant Grant(string[] permissions, bool allDeviceTypes, string[] deviceTypes, string[] facades, PoolEgressSettings? egress) =>
        new("reeve.demo", "/plugins/demo.dll", "ab12", "replica", permissions, allDeviceTypes, deviceTypes, 2, facades, egress, 10_000, null);

    internal static Dictionary<string, (object Value, JsonTypeInfo Info)> Entries()
    {
        var entries = new Dictionary<string, (object, JsonTypeInfo)>();
        var json = PoolEgressJson.Default;
        void Add<T>(string label, T value, JsonTypeInfo<T> info) where T : notnull =>
            entries.Add($"{typeof(T).Name}/{label}", (value, info));

        Add("populated", Settings(), json.PoolEgressSettings);
        Add("populated", new EgressAdmitRequest(InstanceId, "api.example.test", 443), json.EgressAdmitRequest);
        Add("admitted", new EgressAdmitResponse(true), json.EgressAdmitResponse);
        Add("populated", new TlsRootsResponse("-----BEGIN CERTIFICATE-----\nAA==\n-----END CERTIFICATE-----\n"), json.TlsRootsResponse);
        Add("populated", new TlsRejectedRequest(InstanceId, "api.example.test", 443, "CN=Issuer", 6, ["PartialChain", "UntrustedRoot"], "CN=Leaf", At, At.AddDays(90), "AB12"), json.TlsRejectedRequest);
        Add("minimal", new TlsRejectedRequest(InstanceId, "api.example.test", 443, "unknown", 2, [], null, null, null, null), json.TlsRejectedRequest);
        Add("populated", new TlsAcceptedRequest(InstanceId, "api.example.test", 443), json.TlsAcceptedRequest);
        Add("with egress", new CreateInstanceRequest(InstanceId, Guid.NewGuid(), new Dictionary<string, string>(), Grant(["network"], false, ["Light"], ["http.egress"], Settings())), PoolPluginJson.Default.CreateInstanceRequest);
        return entries;
    }

    [Theory]
    [MemberData(nameof(Samples))]
    public void Every_egress_record_survives_the_wire(string name)
    {
        var (value, info) = Entries()[name];

        var json = JsonSerializer.Serialize(value, info);
        var read = JsonSerializer.Deserialize(json, info);

        read.Should().NotBeNull();
        read.Should().BeEquivalentTo(value, options => options.ComparingRecordsByMembers());
        JsonSerializer.Serialize(read, info).Should().Be(json);
    }

    [Fact]
    public void A_create_request_with_egress_settings_round_trips_through_the_plugin_context()
    {
        var request = (CreateInstanceRequest)Entries()["CreateInstanceRequest/with egress"].Value;

        var json = JsonSerializer.Serialize(request, PoolPluginJson.Default.CreateInstanceRequest);
        var read = JsonSerializer.Deserialize(json, PoolPluginJson.Default.CreateInstanceRequest)!;

        read.Grant.Egress.Should().Be(Settings());
        read.Grant.Facades.Should().Equal("http.egress");
    }

    [Fact]
    public void A_create_request_that_says_null_for_egress_reads_as_null_and_one_without_the_member_is_refused()
    {
        var request = new CreateInstanceRequest(InstanceId, Guid.NewGuid(), new Dictionary<string, string>(), Grant([], true, [], [], null));
        var node = JsonNode.Parse(JsonSerializer.Serialize(request, PoolPluginJson.Default.CreateInstanceRequest))!.AsObject();
        var grant = node["grant"]!.AsObject();

        JsonSerializer.Deserialize(node.ToJsonString(), PoolPluginJson.Default.CreateInstanceRequest)!.Grant.Egress.Should().BeNull();
        grant.Remove("egress").Should().BeTrue();
        var withoutMember = () => JsonSerializer.Deserialize(node.ToJsonString(), PoolPluginJson.Default.CreateInstanceRequest);

        withoutMember.Should().Throw<JsonException>();
    }

    [Fact]
    public void The_settings_never_print_the_password()
    {
        var settings = Settings();
        var request = (CreateInstanceRequest)Entries()["CreateInstanceRequest/with egress"].Value;

        settings.ToString().Contains(Secret).Should().BeFalse("the settings print no password");
        settings.ToString().Should().Contain("Password = ***").And.Contain("127.0.0.1").And.Contain("instance");
        request.ToString().Contains(Secret).Should().BeFalse("the request prints no password");
    }

    [Fact]
    public void A_grant_does_not_print_its_proxy_credentials()
    {
        var grant = Grant(["network"], false, ["Light"], ["http.egress"], Settings());

        var text = grant.ToString();

        text.Contains(Secret).Should().BeFalse("the grant prints no password");
        text.Should().Contain("Password = ***").And.Contain("reeve.demo");
    }

    [Fact]
    public void An_unknown_member_is_refused()
    {
        var json = $$"""{"instanceId":"{{InstanceId}}","host":"api.example.test","port":443,"extra":1}""";

        var read = () => JsonSerializer.Deserialize(json, PoolEgressJson.Default.EgressAdmitRequest);

        read.Should().Throw<JsonException>();
    }

    [Fact]
    public void A_missing_member_is_refused()
    {
        var json = $$"""{"instanceId":"{{InstanceId}}","host":"api.example.test"}""";

        var read = () => JsonSerializer.Deserialize(json, PoolEgressJson.Default.EgressAdmitRequest);

        read.Should().Throw<JsonException>();
    }

    [Fact]
    public void A_null_for_a_non_nullable_member_is_refused()
    {
        var json = $$"""{"instanceId":"{{InstanceId}}","host":null,"port":443}""";

        var read = () => JsonSerializer.Deserialize(json, PoolEgressJson.Default.EgressAdmitRequest);

        read.Should().Throw<JsonException>();
    }

    [Fact]
    public void Settings_with_a_null_password_are_refused()
    {
        var json = """{"proxyHost":"127.0.0.1","proxyPort":1080,"username":"u","password":null,"connectTimeoutMs":1,"maxResponseContentBufferBytes":1}""";

        var read = () => JsonSerializer.Deserialize(json, PoolEgressJson.Default.PoolEgressSettings);

        read.Should().Throw<JsonException>();
    }

    [Fact]
    public void Writing_a_null_for_a_non_nullable_member_is_refused()
    {
        var settings = Settings() with { Password = null! };

        var write = () => JsonSerializer.Serialize(settings, PoolEgressJson.Default.PoolEgressSettings);

        write.Should().Throw<JsonException>();
    }
}
