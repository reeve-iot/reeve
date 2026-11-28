using Reeve.Adapters.Protocol.Session;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

internal static class ObservationFrameClassifier
{
    public static string? KindOf(SessionEnvelope envelope, ObservationOptIn optIn)
    {
        if (optIn.IsOff) return null;
        return envelope.Type switch
        {
            SessionFrameType.Snapshot when optIn.Telemetry.HasFlag(ObservedTelemetry.Snapshot) => ObservationOptIn.SnapshotKind,
            SessionFrameType.Data => DataKind(envelope.DataKind, optIn),
            _ => null,
        };
    }

    private static string? DataKind(string? dataKind, ObservationOptIn optIn) => dataKind switch
    {
        null or "" => null,
        SessionDataKinds.State => optIn.Telemetry.HasFlag(ObservedTelemetry.State) ? SessionDataKinds.State : null,
        SessionDataKinds.Discovered => optIn.Telemetry.HasFlag(ObservedTelemetry.Discovered) ? SessionDataKinds.Discovered : null,
        SessionDataKinds.Health => null,
        _ => optIn.DataKinds.Contains(dataKind) ? dataKind : null,
    };
}
