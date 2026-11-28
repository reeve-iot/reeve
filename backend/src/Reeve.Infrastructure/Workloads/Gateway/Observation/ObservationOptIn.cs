using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Reeve.Adapters.Protocol.Session;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

internal sealed record ObservationOptIn(IReadOnlySet<string> DataKinds, ObservedTelemetry Telemetry, string Opt)
{
    public const string OffOpt = "off";
    public const string SnapshotKind = "snapshot";

    private const string FormatVersion = "obs-v1";

    private static readonly HashSet<string> ReservedKinds = new(StringComparer.Ordinal)
    {
        SessionDataKinds.State, SessionDataKinds.Discovered, SessionDataKinds.Health, SnapshotKind,
    };

    public static readonly ObservationOptIn Off = new(new HashSet<string>(StringComparer.Ordinal), ObservedTelemetry.None, OffOpt);

    public bool IsOff => Opt == OffOpt;

    public static ObservationOptIn From(IReadOnlySet<string> dataKinds, ObservedTelemetry telemetry, string pluginTypeId,
        string? pluginVersion)
    {
        var kinds = dataKinds.Where(k => !string.IsNullOrWhiteSpace(k) && !ReservedKinds.Contains(k))
            .ToHashSet(StringComparer.Ordinal);
        if (kinds.Count == 0 && telemetry == ObservedTelemetry.None) return Off;

        var canonical = new StringBuilder();
        foreach (var part in new[]
                     {
                         FormatVersion, pluginTypeId, pluginVersion ?? string.Empty,
                         ((int)telemetry).ToString(CultureInfo.InvariantCulture),
                     }
                     .Concat(kinds.Order(StringComparer.Ordinal)))
            canonical.Append(part.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(part).Append('\n');
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString())))[..32];
        return new ObservationOptIn(kinds, telemetry, hash);
    }
}
