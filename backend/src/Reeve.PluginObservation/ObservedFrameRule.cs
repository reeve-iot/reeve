using Reeve.Adapters.Protocol.Session;
using Reeve.PluginAbstractions;

namespace Reeve.PluginObservation;

public static class ObservedFrameRule
{
    public const string SnapshotKind = "snapshot";

    private static readonly HashSet<string> ReservedKinds = new(StringComparer.Ordinal)
    {
        SessionDataKinds.State, SessionDataKinds.Discovered, SessionDataKinds.Health, SnapshotKind,
    };

    public static IReadOnlySet<string> DataKindsOf(IEnumerable<string> declared) =>
        declared.Where(k => !string.IsNullOrWhiteSpace(k) && !ReservedKinds.Contains(k)).ToHashSet(StringComparer.Ordinal);

    public static string? KindOf(SessionFrameType type, string? dataKind, IReadOnlySet<string> dataKinds,
        ObservedTelemetry telemetry) => type switch
    {
        SessionFrameType.Snapshot when telemetry.HasFlag(ObservedTelemetry.Snapshot) => SnapshotKind,
        SessionFrameType.Data => DataKindOf(dataKind, dataKinds, telemetry),
        _ => null,
    };

    private static string? DataKindOf(string? dataKind, IReadOnlySet<string> dataKinds, ObservedTelemetry telemetry) =>
        dataKind switch
        {
            null or "" => null,
            SessionDataKinds.State => telemetry.HasFlag(ObservedTelemetry.State) ? SessionDataKinds.State : null,
            SessionDataKinds.Discovered => telemetry.HasFlag(ObservedTelemetry.Discovered) ? SessionDataKinds.Discovered : null,
            SessionDataKinds.Health => null,
            _ => dataKinds.Contains(dataKind) ? dataKind : null,
        };
}
