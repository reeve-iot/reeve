using Reeve.Adapters.Protocol;
using Reeve.PluginAbstractions;

namespace PluginForPool;

public sealed partial class PoolFixturePlugin : IAdapterTelemetryIngestor, IAdapterDataFrameIngestor, IAdapterObservationConsumer, IAdapterObservationCheckpointSource
{
    public Task IngestDiscoveredDeviceAsync(DiscoveredDeviceMessage message, CancellationToken cancellationToken = default) =>
        IngestFixtureAsync($"discovered:{DescribeDiscovered(message)}", cancellationToken);

    public Task IngestDeviceStateAsync(DeviceStateMessage message, CancellationToken cancellationToken = default) =>
        IngestFixtureAsync($"state:{DescribeState(message)}", cancellationToken);

    public Task IngestAdapterDataFrameAsync(string dataKind, string payloadJson, CancellationToken cancellationToken = default) =>
        IngestFixtureAsync($"data:{dataKind}|{payloadJson}", cancellationToken);

    public IReadOnlySet<string> ObservedDataKinds => Fact(FixtureObservedKinds());

    public ObservedTelemetry ObservedTelemetry => Fact(FixtureObservedTelemetry());

    public ValueTask ObserveAsync(AdapterObservation observation, CancellationToken ct) =>
        ObserveFixtureAsync($"observe:{DescribeObservation(observation)}", ct);

    public ValueTask OnObservationGapAsync(AdapterObservationGap gap, CancellationToken ct) =>
        ObserveFixtureAsync($"gap:{gap.Reason}", ct);

    public ValueTask<AdapterObservationCheckpoint?> CreateCheckpointAsync(WorkloadInstanceRef instance, CancellationToken ct) =>
        CreateFixtureCheckpointAsync(instance, ct);

    public ValueTask RestoreCheckpointAsync(WorkloadInstanceRef instance, string checkpointJson, CancellationToken ct) =>
        RestoreFixtureCheckpointAsync(instance, checkpointJson, ct);

    private static string DescribeObservation(AdapterObservation observation) =>
        string.Join('|', observation.Instance.InstanceId, observation.Instance.WorkloadId, observation.SessionId, observation.Sequence, observation.FrameKind, observation.PayloadJson, observation.MessageId, observation.ReceivedAtUtc.ToString("O"));

    private static string DescribeDiscovered(DiscoveredDeviceMessage message) =>
        string.Join('|', message.ExternalId, message.Vendor, message.ProductId, message.Model, message.FriendlyName, string.Join(',', message.Capabilities ?? []), TypesOf(message.Metadata));

    private static string DescribeState(DeviceStateMessage message) =>
        string.Join('|', message.ExternalId, message.SignalQuality, message.Timestamp?.ToString("O"), message.SequenceNumber, TypesOf(message.Telemetry));

    private static string TypesOf(IDictionary<string, object>? values) =>
        values is null ? "none" : string.Join(',', values.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}={pair.Value?.GetType().Name ?? "null"}"));

    private IReadOnlySet<string> FixtureObservedKinds()
    {
        var kinds = Setting("observed-kinds", "");
        return kinds == "throw"
            ? throw new InvalidOperationException("observed kinds refused")
            : kinds.Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
    }

    private ObservedTelemetry FixtureObservedTelemetry()
    {
        var telemetry = Setting("observed-telemetry", "");
        return telemetry == "throw"
            ? throw new InvalidOperationException("observed telemetry refused")
            : telemetry.Length == 0 ? ObservedTelemetry.None : (ObservedTelemetry)int.Parse(telemetry);
    }

    private async Task IngestFixtureAsync(string what, CancellationToken cancellationToken)
    {
        Probe($"ingest:{what}");
        await AdapterStepAsync("ingest", cancellationToken);
    }

    private async ValueTask ObserveFixtureAsync(string what, CancellationToken cancellationToken)
    {
        Probe($"observation:{what}");
        await AdapterStepAsync("observe", cancellationToken);
    }

    private async ValueTask<AdapterObservationCheckpoint?> CreateFixtureCheckpointAsync(WorkloadInstanceRef instance, CancellationToken cancellationToken)
    {
        Probe($"checkpoint-create:{instance.WorkloadId}");
        await AdapterStepAsync("checkpoint", cancellationToken);
        return Setting("checkpoint", "") == "complete" ? new AdapterObservationCheckpoint("{\"fixture\":true}", true) : null;
    }

    private async ValueTask RestoreFixtureCheckpointAsync(WorkloadInstanceRef instance, string checkpointJson, CancellationToken cancellationToken)
    {
        Probe($"checkpoint-restore:{instance.WorkloadId}:{checkpointJson.Length}");
        await AdapterStepAsync("checkpoint", cancellationToken);
        Probe($"checkpoint-restored:{instance.WorkloadId}");
    }

    private Task AdapterStepAsync(string key, CancellationToken cancellationToken)
    {
        switch (Setting(key, ""))
        {
            case "throw":
                throw new InvalidOperationException($"{key} refused");
            case "wait":
                WaitForFile(_config["adapter-gate"]);
                break;
        }

        return Task.CompletedTask;
    }
}
