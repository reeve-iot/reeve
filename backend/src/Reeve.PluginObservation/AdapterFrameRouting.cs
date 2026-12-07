using Reeve.Adapters.Protocol.Session;

namespace Reeve.PluginObservation;

public enum AdapterFrameRoute
{
    Unhandled,
    Snapshot,
    State,
    Discovered,
    Health,
    PrivateData,
    ShapeHeuristic,
    CommandResponse,
}

public static class AdapterFrameRouting
{
    private const string CandidateMarkerSuffix = "-candidate";

    public static AdapterFrameRoute Of(SessionFrameType type, string? dataKind) => type switch
    {
        SessionFrameType.Snapshot => AdapterFrameRoute.Snapshot,
        SessionFrameType.CommandResponse => AdapterFrameRoute.CommandResponse,
        SessionFrameType.Data => DataRoute(dataKind),
        _ => AdapterFrameRoute.Unhandled,
    };

    public static bool TryGetCandidateType(string[]? capabilities, out string candidateType)
    {
        candidateType = string.Empty;
        if (capabilities is null)
        {
            return false;
        }

        foreach (var capability in capabilities)
        {
            if (string.IsNullOrEmpty(capability) || !capability.EndsWith(CandidateMarkerSuffix, StringComparison.Ordinal))
            {
                continue;
            }

            var type = capability[..^CandidateMarkerSuffix.Length];
            if (type.Length == 0)
            {
                continue;
            }

            candidateType = type;
            return true;
        }

        return false;
    }

    private static AdapterFrameRoute DataRoute(string? dataKind) => dataKind switch
    {
        SessionDataKinds.State => AdapterFrameRoute.State,
        SessionDataKinds.Discovered => AdapterFrameRoute.Discovered,
        SessionDataKinds.Health => AdapterFrameRoute.Health,
        { Length: > 0 } => AdapterFrameRoute.PrivateData,
        _ => AdapterFrameRoute.ShapeHeuristic,
    };
}
