using AwesomeAssertions;
using Reeve.PluginHost.Native.Tests.Suite;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.PluginHost.Native.Tests;

public sealed class ConnectionTests(NativeBuild build) : BehaviourTests(build)
{
    private const string Gateway = """{"resourceId":"gateway"}""";

    [Fact]
    public async Task A_connection_is_held_from_acquire_to_release() =>
        (await SameAsync(async plugin =>
        {
            plugin.Facades = [HostFacades.ConnectionOwnership];
            await plugin.StartAsync();
            foreach (var step in new[] { "is_owned", "release", "acquire", "is_owned", "acquire", "release", "is_owned", "acquire" })
            {
                await plugin.HostAsync($"connection.{step}", Gateway);
            }

            await plugin.StopAsync();
            await plugin.DisposeInstanceAsync();
        })).Where(line => line.Contains("held")).Select(line => line.Contains("true")).Should().Equal(false, true, true, false, false, true);

    [Fact]
    public async Task Commands_and_a_resync_reach_the_holder() =>
        (await SameAsync(async plugin =>
        {
            plugin.Facades = [HostFacades.ConnectionOwnership];
            await plugin.StartAsync();
            await plugin.HostAsync("connection.acquire", Gateway);
            await plugin.HostAsync("connection.command", """{"resourceId":"gateway","sourceId":"lamp-1","command":{"deviceType":"Light","values":[{"key":"isOn","kind":"Toggle","boolValue":true}]}}""");
            await plugin.HostAsync("connection.command", """{"resourceId":"gateway","sourceId":"lamp-1","commandName":"remove","payloadJson":"{}"}""");
            await plugin.HostAsync("connection.resync", Gateway);
        })).Where(line => line.StartsWith($"host {BaselineTargets.DeviceEvent}")).Should().HaveCount(6);

    [Theory]
    [InlineData("connection.command", """{"resourceId":"gateway","sourceId":"lamp-1","commandName":"remove","payloadJson":"{}"}""", "CONNECTION_UNAVAILABLE")]
    [InlineData("connection.resync", Gateway, "CONNECTION_UNAVAILABLE")]
    [InlineData("connection.acquire", """{"resourceId":""}""", "INVALID_ARGUMENT")]
    public async Task What_the_host_refuses_is_told(string operation, string request, string code) =>
        (await SameAsync(async plugin =>
        {
            plugin.Facades = [HostFacades.ConnectionOwnership];
            await plugin.StartAsync();
            await plugin.HostAsync(operation, request);
        })).Should().Contain(line => line.Contains(code));

    [Theory]
    [InlineData("""{"resourceId":"gateway","sourceId":"lamp-1"}""")]
    [InlineData("""{"resourceId":"gateway","sourceId":"lamp-1","commandName":"remove"}""")]
    [InlineData("""{"resourceId":"gateway","sourceId":"lamp-1","commandName":"remove","payloadJson":"{}","command":{"deviceType":"Light","values":[]}}""")]
    public async Task A_command_that_is_neither_typed_nor_raw_is_refused(string request)
    {
        await using var plugin = await StartNativeAsync();
        plugin.Facades = [HostFacades.ConnectionOwnership];
        await plugin.StartAsync();

        (await plugin.HostAsync("connection.command", request))!.Body.Should().StartWith("INVALID_ARGUMENT: A command needs either");
    }
}
