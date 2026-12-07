using Reeve.Adapters.Protocol.Session;
using Reeve.PluginObservation;

namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

internal static class ObservationFrameClassifier
{
    public static string? KindOf(SessionEnvelope envelope, ObservationOptIn optIn)
    {
        if (optIn.IsOff) return null;
        return ObservedFrameRule.KindOf(envelope.Type, envelope.DataKind, optIn.DataKinds, optIn.Telemetry);
    }
}
