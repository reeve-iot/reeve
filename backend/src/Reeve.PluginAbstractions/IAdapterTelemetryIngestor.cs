using Reeve.Adapters.Protocol;

namespace Reeve.PluginAbstractions;

/// <summary>Optional capability for a session-plane adapter plugin to run its own vendor→canonical parse,
/// restoring fidelity the generic fallback drops. When vendor payload is absent, degrade gracefully — NEVER drop the device.</summary>
public interface IAdapterTelemetryIngestor
{
    /// <summary>Ingest a typed discovered-device frame: run the plugin's discovery parse and emit via DeviceEvents.</summary>
    Task IngestDiscoveredDeviceAsync(DiscoveredDeviceMessage message, CancellationToken cancellationToken = default);

    /// <summary>Ingest a typed device-state frame: run the plugin's state/scene parse and emit via DeviceEvents.</summary>
    Task IngestDeviceStateAsync(DeviceStateMessage message, CancellationToken cancellationToken = default);
}
