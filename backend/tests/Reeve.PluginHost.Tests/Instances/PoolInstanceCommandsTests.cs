using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Tests.Instances;

public sealed class PoolInstanceCommandsTests
{
    private const string Source = "device-1";

    [Fact]
    public async Task A_raw_command_reaches_the_plugin()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = await CreatedAndStartedAsync(rig);

        await rig.CommandAsync(id, Source, "echo", "{\"x\":1}");
        await rig.WaitForAsync<DeviceEventRequest>(1);

        var recorded = rig.Recorded<DeviceEventRequest>().Single();
        recorded.Kind.Should().Be(DeviceEventRequest.RawState);
        recorded.DeviceSourceId.Should().Be(Source);
        recorded.StateJson.Should().Be("{\"x\":1}");
    }

    [Fact]
    public async Task A_typed_command_reaches_the_plugin_as_the_same_command()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = await CreatedAndStartedAsync(rig);
        var command = DeviceCommand.Single(DeviceType.Switch, new DeviceCommandValue("power", CapabilityKind.Toggle, BoolValue: true));

        await rig.TypedCommandAsync(id, Source, command);
        await rig.WaitForAsync<DeviceEventRequest>(1);

        var recorded = rig.Recorded<DeviceEventRequest>().Single();
        recorded.Kind.Should().Be(DeviceEventRequest.State);
        recorded.DeviceSourceId.Should().Be(Source);
        var state = PoolCanonicalStates.FromWire(recorded.CanonicalState!).Should().BeOfType<SwitchDevice>().Subject;
        state.Channels.Single().IsOn.Should().BeTrue();
    }

    [Fact]
    public async Task Resync_reaches_the_plugin()
    {
        await using var rig = await PoolRig.StartAsync();
        var probe = rig.NewProbe();
        var id = Guid.NewGuid();
        await rig.CreateAsync(rig.CreateRequest(id, probe));
        await rig.StartInstanceAsync(id);

        await rig.ResyncAsync(id);

        probe.Lines().Should().Contain("resync");
    }

    [Fact]
    public async Task Redescribe_answers_the_plugins_result()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = await CreatedAndStartedAsync(rig, ("redescribe", "described"));

        var answer = await rig.RedescribeAsync(id, Source);

        answer.Kind.Should().Be(RedescribeAnswer.Described);
        answer.Devices.Should().ContainSingle().Which.SourceId.Should().Be(Source);
    }

    [Fact]
    public async Task A_notification_reaches_the_sink()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = await CreatedAndStartedAsync(rig);

        await rig.NotifyAsync(id, "Hello", "World");
        await rig.WaitForAsync<DeviceEventRequest>(1);

        var recorded = rig.Recorded<DeviceEventRequest>().Single();
        recorded.DeviceSourceId.Should().Be("notifications");
        JsonDocument.Parse(recorded.StateJson!).RootElement.GetProperty("title").GetString().Should().Be("Hello");
    }

    [Fact]
    public async Task A_sink_that_throws_fails_the_call_as_plugin_failed()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = await CreatedAndStartedAsync(rig);

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => rig.NotifyAsync(id, "fail", "World"));

        failure.Code.Should().Be(PluginCallCodes.PluginFailed);
        failure.Message.Should().Be("InvalidOperationException: notification refused");
    }

    [Fact]
    public async Task A_test_notification_answers_the_channel_results()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = await CreatedAndStartedAsync(rig);

        var answer = await rig.TestNotifyAsync(id, "Hello", "World");

        answer.Results.Should().Equal(new NotificationChannelResult("fixture", true, null));
    }

    [Fact]
    public async Task A_not_supported_command_is_refused_as_plugin_not_supported()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = await CreatedAndStartedAsync(rig, ("typed", "unsupported"));
        var command = DeviceCommand.Single(DeviceType.Switch, new DeviceCommandValue("power", CapabilityKind.Toggle, BoolValue: true));

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => rig.TypedCommandAsync(id, Source, command));

        failure.Code.Should().Be(PluginCallCodes.PluginNotSupported);
    }

    [Fact]
    public async Task A_command_for_an_unknown_instance_is_refused()
    {
        await using var rig = await PoolRig.StartAsync();

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => rig.CommandAsync(Guid.NewGuid(), Source, "echo", "{}"));

        failure.Code.Should().Be(PluginCallCodes.InstanceUnknown);
    }

    private static async Task<Guid> CreatedAndStartedAsync(PoolRig rig, params (string Key, string Value)[] config)
    {
        var id = Guid.NewGuid();
        await rig.CreateAsync(rig.CreateRequest(id, null, config));
        await rig.StartInstanceAsync(id);
        return id;
    }
}
