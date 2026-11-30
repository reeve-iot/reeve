using Reeve.Contracts.Devices.Canonical;
using AwesomeAssertions;
using Reeve.PluginAbstractions;

namespace Reeve.Domain.Tests;

public sealed class RedescribeCompatibilityTests
{
    [Fact]
    public async Task MinimalPluginGetsSafeRedescribeDefaults()
    {
        IInputPlugin plugin = new MinimalPlugin();

        plugin.SupportsRedescribe.Should().BeFalse();
        var result = await plugin.RedescribeDeviceAsync("source", new RedescribeOptions(), CancellationToken.None);
        result.Should().BeOfType<RedescribeResult.NotSupported>();
    }

    [Fact]
    public void FivePointZeroRecordConstructionKeepsTheOriginalPositionalShapeAndDefaults()
    {
        var channel = new DiscoveredSwitchChannel(4, "Relay", "state", true);
        var capability = new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, true, "Outlets");
        var device = new DiscoveredSwitchDevice("source", "Device", null, [channel]);

        channel.SourceId.Should().BeNull();
        capability.Channels.Should().BeNull();
        device.Replacements.Should().BeNull();
    }

    private sealed class MinimalPlugin : IInputPlugin
    {
        public Task TriggerResyncAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson,
            CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
