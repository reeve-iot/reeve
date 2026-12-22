using Reeve.Adapters.Protocol;
using Reeve.PluginAbstractions;

namespace PluginForPool;

public sealed partial class PoolFixturePlugin : IAdapterTelemetryIngestor, IAdapterDataFrameIngestor, IAdapterObservationConsumer, IAdapterObservationCheckpointSource
{
    public Task IngestDiscoveredDeviceAsync(DiscoveredDeviceMessage message, CancellationToken cancellationToken = default) =>
        IngestFixtureAsync($"discovered:{DescribeDiscovered(message)}");

    public async Task IngestDeviceStateAsync(DeviceStateMessage message, CancellationToken cancellationToken = default)
    {
        await IngestFixtureAsync($"state:{DescribeState(message)}");
        if (Setting("ingested-state", "") == "report")
        {
            await _host.DeviceEvents.DeviceStateChangedAsync(message.ExternalId, "{\"on\":true}", cancellationToken);
        }
    }

    public Task IngestAdapterDataFrameAsync(string dataKind, string payloadJson, CancellationToken cancellationToken = default) =>
        IngestFixtureAsync($"data:{dataKind}|{payloadJson}");

    public IReadOnlySet<string> ObservedDataKinds => throw NeverRead();

    public ObservedTelemetry ObservedTelemetry => throw NeverRead();

    public ValueTask ObserveAsync(AdapterObservation observation, CancellationToken ct) => throw NeverRead();

    public ValueTask OnObservationGapAsync(AdapterObservationGap gap, CancellationToken ct) => throw NeverRead();

    public ValueTask<AdapterObservationCheckpoint?> CreateCheckpointAsync(WorkloadInstanceRef instance, CancellationToken ct) => throw NeverRead();

    public ValueTask RestoreCheckpointAsync(WorkloadInstanceRef instance, string checkpointJson, CancellationToken ct) => throw NeverRead();

    private static InvalidOperationException NeverRead() => new("no host reads the observation contracts");

    private static string DescribeDiscovered(DiscoveredDeviceMessage message) =>
        string.Join('|', message.ExternalId, message.Vendor, message.ProductId, message.Model, message.FriendlyName, string.Join(',', message.Capabilities ?? []), TypesOf(message.Metadata));

    private static string DescribeState(DeviceStateMessage message) =>
        string.Join('|', message.ExternalId, message.SignalQuality, message.Timestamp?.ToString("O"), message.SequenceNumber, TypesOf(message.Telemetry));

    private static string TypesOf(IDictionary<string, object>? values) =>
        values is null ? "none" : string.Join(',', values.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}={pair.Value?.GetType().Name ?? "null"}"));

    private Task IngestFixtureAsync(string what)
    {
        Probe($"ingest:{what}");
        switch (Setting("ingest", ""))
        {
            case ThrowSetting:
                throw new InvalidOperationException("ingest refused");
            case "wait":
                WaitForFile(_config["adapter-gate"]);
                break;
        }

        return Task.CompletedTask;
    }
}
