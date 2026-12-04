using System.Text.Json;
using AwesomeAssertions;
using Reeve.Adapters.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Tests.Egress;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.PluginHost.Tests.Instances;

public sealed class AdapterEndpointsTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private static readonly DateTimeOffset Moment = new(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);

    public static TheoryData<string> Targets => new(AdapterTargets.Discovered, AdapterTargets.State, AdapterTargets.DataFrame);

    private static async Task<Guid> CreatedAsync(PoolRig rig, ProbeFile probe, params (string Key, string Value)[] config)
    {
        var instance = Guid.NewGuid();
        await rig.CreateAsync(rig.CreateRequest(instance, probe, config));
        return instance;
    }

    private static Task<PoolEmpty> MessageAsync(PoolRig rig, string target, Guid instance, JsonElement message) =>
        rig.CallAsync(target, new AdapterMessageRequest(instance, message), PoolPluginJson.Default.AdapterMessageRequest, PoolProtocolJson.Default.PoolEmpty, null, CancellationToken.None);

    private static Task<PoolEmpty> FrameAsync(PoolRig rig, Guid instance, string kind, string payload) =>
        rig.CallAsync(AdapterTargets.DataFrame, new AdapterDataFrameRequest(instance, kind, payload), PoolPluginJson.Default.AdapterDataFrameRequest, PoolProtocolJson.Default.PoolEmpty, null, CancellationToken.None);

    private static Task CallOf(PoolRig rig, string target, Guid instance) => target switch
    {
        AdapterTargets.Discovered => MessageAsync(rig, target, instance, JsonSerializer.SerializeToElement(new DiscoveredDeviceMessage("dev-1", "Acme"), AdapterProtocolJsonContext.Default.DiscoveredDeviceMessage)),
        AdapterTargets.State => MessageAsync(rig, target, instance, JsonSerializer.SerializeToElement(new DeviceStateMessage("dev-1", new Dictionary<string, object>()), AdapterProtocolJsonContext.Default.DeviceStateMessage)),
        _ => FrameAsync(rig, instance, "vendor.frame", "{}"),
    };

    [Fact]
    public async Task A_state_message_reaches_the_plugin_with_json_element_values()
    {
        await using var rig = await PoolRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = await CreatedAsync(rig, probe);
        var telemetry = new Dictionary<string, object>
        {
            ["number"] = 21.5,
            ["label"] = "warm",
            ["nested"] = new Dictionary<string, object> { ["a"] = 1 },
            ["nothing"] = null!,
        };
        var state = new DeviceStateMessage("dev-1", telemetry, 87, Moment, 12);

        await Guarded.For(MessageAsync(rig, AdapterTargets.State, instance, JsonSerializer.SerializeToElement(state, AdapterProtocolJsonContext.Default.DeviceStateMessage)), "the state ingest");

        probe.Lines().Should().Contain("ingest:state:dev-1|87|2026-03-04T05:06:07.0000000+00:00|12|label=JsonElement,nested=JsonElement,nothing=null,number=JsonElement");
    }

    [Fact]
    public async Task A_discovered_message_reaches_the_plugin_member_by_member()
    {
        await using var rig = await PoolRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = await CreatedAsync(rig, probe);
        var full = new DiscoveredDeviceMessage("dev-2", "Acme", "P-1", "M-2", "Lamp", ["on", "dim"], new Dictionary<string, object> { ["fw"] = "1.2", ["count"] = 3 });
        var minimal = new DiscoveredDeviceMessage("dev-3", "Acme");

        await Guarded.For(MessageAsync(rig, AdapterTargets.Discovered, instance, JsonSerializer.SerializeToElement(full, AdapterProtocolJsonContext.Default.DiscoveredDeviceMessage)), "the full discovery ingest");
        await Guarded.For(MessageAsync(rig, AdapterTargets.Discovered, instance, JsonSerializer.SerializeToElement(minimal, AdapterProtocolJsonContext.Default.DiscoveredDeviceMessage)), "the minimal discovery ingest");

        probe.Lines().Should().Contain("ingest:discovered:dev-2|Acme|P-1|M-2|Lamp|on,dim|count=JsonElement,fw=JsonElement");
        probe.Lines().Should().Contain("ingest:discovered:dev-3|Acme|||||none");
    }

    [Fact]
    public async Task A_data_frame_reaches_the_plugin_with_its_kind_and_exact_payload_text()
    {
        await using var rig = await PoolRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = await CreatedAsync(rig, probe);
        const string payload = """{ "a" :  1,"b":[ ],"c":"é" }""";

        await Guarded.For(FrameAsync(rig, instance, "vendor.frame", payload), "the data frame ingest");

        probe.Lines().Should().Contain($"ingest:data:vendor.frame|{payload}");
    }

    [Theory]
    [MemberData(nameof(Targets))]
    public async Task A_plugin_that_throws_in_an_ingest_is_answered_as_a_plugin_failure(string target)
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = await CreatedAsync(rig, rig.NewProbe(), ("ingest", "throw"));

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => CallOf(rig, target, instance)).WaitAsync(HangGuard);

        failure.Code.Should().Be(PluginCallCodes.PluginFailed);
        failure.Message.Should().Contain("ingest refused");
    }

    [Theory]
    [InlineData(AdapterTargets.Discovered)]
    [InlineData(AdapterTargets.State)]
    public async Task A_message_that_does_not_bind_is_refused_without_echoing_it(string target)
    {
        await using var rig = await PoolRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = await CreatedAsync(rig, probe);

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => MessageAsync(rig, target, instance, JsonSerializer.SerializeToElement(new[] { "unbound-marker" }))).WaitAsync(HangGuard);

        failure.Code.Should().Be(PluginCallCodes.PluginArgumentInvalid);
        failure.Message.Should().NotContain("unbound-marker");
        probe.Lines().Should().NotContain(line => line.StartsWith("ingest:", StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Targets))]
    public async Task A_target_of_a_contract_the_instance_lacks_answers_capability_missing(string target)
    {
        await using var rig = await PoolRig.StartAsync();
        var bare = Guid.NewGuid();
        await rig.CreateAsync(rig.BareCreateRequest(bare));

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => CallOf(rig, target, bare)).WaitAsync(HangGuard);

        failure.Code.Should().Be(PluginCallCodes.CapabilityMissing);
    }

    [Theory]
    [MemberData(nameof(Targets))]
    public async Task A_target_naming_an_instance_the_pool_does_not_have_answers_instance_unknown(string target)
    {
        await using var rig = await PoolRig.StartAsync();

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => CallOf(rig, target, Guid.NewGuid())).WaitAsync(HangGuard);

        failure.Code.Should().Be(PluginCallCodes.InstanceUnknown);
    }
}
