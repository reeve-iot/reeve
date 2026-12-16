using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;

namespace Reeve.Roll.Switch;

public sealed class RollSwitchRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [new RollSwitchFactory()];
}

public sealed class RollSwitchFactory : IPluginFactory
{
    public string PluginTypeId => "roll.switch-endpoint";
    public string DisplayName => "Roll harness switch endpoint";
    public string Description => "Reports an on/off switch posted to its endpoint as a canonical device.";
    public PluginCategory Category => PluginCategory.Input;
    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];
    public IReadOnlyList<string> RequestedPermissions => [PluginPermissions.HttpEndpoints];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
        => new RollSwitchPlugin(host);
}

internal sealed class RollSwitchPlugin(IPluginHostServices host) : IHttpEndpointPlugin
{
    private const string SourceId = "endpoint-switch-1";
    private const string FriendlyName = "Endpoint Switch 1";

    private static readonly IReadOnlyDictionary<string, string> NoHeaders = new Dictionary<string, string>();

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public async Task<HttpEndpointResponse> HandleRequestAsync(HttpEndpointRequest request, CancellationToken ct)
    {
        if (!string.Equals(request.Method, "POST", StringComparison.OrdinalIgnoreCase) || request.Path.Trim('/') != "switch")
            return new HttpEndpointResponse(404, NoHeaders, null);

        bool isOn;
        switch ((request.Body ?? string.Empty).Trim().ToUpperInvariant())
        {
            case "ON":
                isOn = true;
                break;
            case "OFF":
                isOn = false;
                break;
            default:
                return new HttpEndpointResponse(400, NoHeaders, "The body is ON or OFF.");
        }

        await host.DeviceEvents.DeviceDiscoveredAsync(
            new DiscoveredSwitchDevice(SourceId, FriendlyName, null, [new DiscoveredSwitchChannel(1, "Switch", "state", false)]), ct);
        await host.DeviceEvents.DeviceStateChangedAsync(
            SourceId, new SwitchDevice(Guid.Empty, SourceId, FriendlyName, true, null, [new SwitchChannel(1, isOn)]), null, ct);
        await host.DeviceEvents.DeviceAvailabilityChangedAsync(SourceId, true, ct);
        return new HttpEndpointResponse(204, NoHeaders, null);
    }
}
