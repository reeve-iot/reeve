using Microsoft.Extensions.Logging;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;

namespace NativePluginTwin;

public sealed partial class TwinPlugin : IInputPlugin
{
    private const string Lamp = "lamp-1";

    private readonly Guid instanceId;
    private readonly IReadOnlyDictionary<string, string> config;
    private readonly IPluginHostServices host;
    private PluginHealthReport health = new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);

    public TwinPlugin(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
    {
        this.instanceId = instanceId;
        this.config = config;
        this.host = host;
        if (config.GetValueOrDefault("create") == "fail")
        {
            throw new InvalidOperationException("The configuration is refused.");
        }
    }

    public bool SupportsTypedCommands => true;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (config.GetValueOrDefault("start") == "fail")
        {
            throw new InvalidOperationException("The bridge does not answer.");
        }

        host.Logger.LogInformation("Started with {Name}", config.GetValueOrDefault("name", "no name"));
        await DiscoverAsync(cancellationToken);
        RegisterRefreshContext();
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        leases.Clear();
        await host.DeviceEvents.DeviceAvailabilityChangedAsync(Lamp, false, cancellationToken);
    }

    public PluginHealthReport GetHealth() => health;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public Task TriggerResyncAsync(CancellationToken cancellationToken) => DiscoverAsync(cancellationToken);

    public async Task SendDeviceCommandAsync(string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
    {
        var value = command.Values[0];
        if (value.BoolValue is not { } on)
        {
            throw new NotSupportedException($"The lamp cannot set {value.Key}.");
        }

        await host.DeviceEvents.DeviceStateChangedAsync(
            deviceSourceId,
            new LightDevice(Guid.Empty, deviceSourceId, "Lamp", true, null, on) { ReportedKeys = new HashSet<string> { "isOn" } },
            """{"on":1}""",
            cancellationToken);
    }

    public async Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken)
    {
        switch (commandName)
        {
            case "raw_state":
                await host.DeviceEvents.DeviceStateChangedAsync(deviceSourceId, payloadJson, cancellationToken);
                break;
            case "remove":
                await host.DeviceEvents.DeviceRemovedAsync(deviceSourceId, cancellationToken);
                break;
            case "press":
                await host.DeviceEvents.DeviceEventOccurredAsync(
                    deviceSourceId,
                    new DeviceEventOccurredEvent(Guid.Empty, "button", new DeviceEventPayload(ButtonIndex: 1), DateTimeOffset.UnixEpoch),
                    cancellationToken: cancellationToken);
                break;
            case "degrade":
                health = new PluginHealthReport(PluginHealthStatus.Degraded, payloadJson, DateTimeOffset.UnixEpoch);
                break;
            case "argument":
                throw new ArgumentException("The payload is wrong.");
            case "timeout":
                throw new TimeoutException("The lamp does not answer.");
            case "wait":
                try
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    await host.DeviceEvents.DeviceAvailabilityChangedAsync(deviceSourceId, false, CancellationToken.None);
                    throw;
                }

                break;
            default:
                throw new NotSupportedException($"The lamp does not know {commandName}.");
        }
    }

    private async Task DiscoverAsync(CancellationToken cancellationToken)
    {
        await host.DeviceEvents.DeviceDiscoveredAsync(
            new DiscoveredLightDevice(Lamp, "Lamp", null, new DiscoveredToggleFeature("isOn", "Power", true)),
            cancellationToken);
        await host.DeviceEvents.DeviceAvailabilityChangedAsync(Lamp, true, cancellationToken);
    }
}
