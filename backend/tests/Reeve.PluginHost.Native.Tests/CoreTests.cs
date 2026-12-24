using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginHost.Native.Tests.Suite;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.PluginHost.Native.Tests;

public sealed class CoreTests(NativeBuild build) : BehaviourTests(build)
{
    [Fact]
    public async Task An_instance_starts_reports_its_devices_and_ends()
    {
        var lines = await SameAsync(async plugin =>
        {
            await plugin.StartAsync(("name", "Büro"));
            await plugin.StopAsync();
            await plugin.DisposeInstanceAsync();
        });

        lines.Should().Contain("log Information Started with Büro");
        lines.Count(line => line.StartsWith("host ", StringComparison.Ordinal)).Should().Be(3);
    }

    [Fact]
    public async Task A_failed_start_says_why() =>
        (await SameAsync(plugin => plugin.StartAsync(("start", "fail")))).Should().Contain(line => line.Contains("The bridge does not answer."));

    [Fact]
    public async Task A_typed_command_reports_the_new_state() =>
        (await SameAsync(async plugin =>
        {
            await plugin.StartAsync();
            await CommandAsync(plugin, DeviceCommandValue.Toggle("isOn", true));
        })).Should().Contain(line => line.StartsWith("host ") && line.Contains("""{\"on\":1}"""));

    [Fact]
    public async Task A_command_the_plugin_does_not_know_is_not_supported() =>
        (await SameAsync(async plugin =>
        {
            await plugin.StartAsync();
            await CommandAsync(plugin, DeviceCommandValue.Number("brightness", 40));
        })).Should().Contain(line => line.Contains(PluginCallCodes.PluginNotSupported));

    [Theory]
    [InlineData("raw_state", """{"on":1}""")]
    [InlineData("remove", "{}")]
    [InlineData("press", "{}")]
    [InlineData("argument", "{}")]
    [InlineData("timeout", "{}")]
    [InlineData("unknown", "{}")]
    public Task A_command_in_the_vendors_words_does_the_same(string command, string payload) =>
        SameAsync(async plugin =>
        {
            await plugin.StartAsync();
            await RawAsync(plugin, command, payload);
        });

    [Fact]
    public async Task A_resync_reports_the_devices_again() =>
        (await SameAsync(async plugin =>
        {
            await plugin.StartAsync();
            await plugin.CallAsync(InputTargets.Resync, new ResyncRequest(Side.InstanceId), PoolPluginJson.Default.ResyncRequest, PoolProtocolJson.Default.PoolEmpty);
        })).Count(line => line.StartsWith("host ")).Should().Be(4);

    [Fact]
    public async Task Reported_health_is_what_the_pool_reads() =>
        (await SameAsync(async plugin =>
        {
            await plugin.StartAsync();
            await RawAsync(plugin, "degrade", "one lamp is gone");
            await plugin.CallAsync(LifecycleTargets.Health, new InstanceRef(Side.InstanceId), PoolPluginJson.Default.InstanceRef, PoolPluginJson.Default.PluginHealthReport);
        })).Should().Contain(line => line.Contains("one lamp is gone") && line.StartsWith("answer"));

    [Fact]
    public async Task Health_the_plugin_is_asked_for_is_what_the_pool_reads() =>
        (await SameAsync(
            async plugin =>
            {
                await plugin.StartAsync();
                await RawAsync(plugin, "degrade", "one lamp is gone");
                await plugin.CallAsync(LifecycleTargets.Health, new InstanceRef(Side.InstanceId), PoolPluginJson.Default.InstanceRef, PoolPluginJson.Default.PluginHealthReport);
            },
            leftOut: string.Empty)).Should().Contain(line => line.Contains("one lamp is gone") && line.StartsWith("answer"));

    [Fact]
    public async Task A_plugin_that_is_asked_for_its_health_cannot_report_it()
    {
        await using var plugin = await StartNativeAsync(leftOut: string.Empty);
        await plugin.StartAsync();

        var answer = await plugin.HostAsync("health.report", """{"status":"Degraded","checkedAtUtc":"1970-01-01T00:00:00+00:00"}""");

        answer!.Body.Should().Contain("INVALID_OPERATION").And.Contain("health.get");
    }

    [Fact]
    public Task A_plugin_notices_that_its_call_was_given_up() =>
        SameAsync(async plugin =>
        {
            await plugin.StartAsync();
            using var giveUp = new CancellationTokenSource();
            var waiting = RawAsync(plugin, "wait", "{}", giveUp.Token);
            await giveUp.CancelAsync();
            await waiting;
            await plugin.WaitForAsync("\"online\":false");
        }, inAnyOrder: true);

    private static Task CommandAsync(Side plugin, DeviceCommandValue value) =>
        plugin.CallAsync(
            InputTargets.TypedCommand,
            new TypedCommandRequest(Side.InstanceId, "lamp-1", DeviceCommand.Single(DeviceType.Light, value)),
            PoolPluginJson.Default.TypedCommandRequest,
            PoolProtocolJson.Default.PoolEmpty);

    private static Task RawAsync(Side plugin, string command, string payload, CancellationToken cancellationToken = default) =>
        plugin.CallAsync(
            InputTargets.Command,
            new RawCommandRequest(Side.InstanceId, "lamp-1", command, payload),
            PoolPluginJson.Default.RawCommandRequest,
            PoolProtocolJson.Default.PoolEmpty,
            cancellationToken);
}
