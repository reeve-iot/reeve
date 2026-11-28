using Reeve.Adapters.Protocol.Session;

namespace Reeve.Infrastructure.Workloads.Gateway;

public static class WorkloadProtocolPolicy
{
    public const string BackendVersion = "1";

    public const string BackendMinSupported = "1";

    public static ProtocolRange BackendRange { get; } = new(BackendVersion, BackendMinSupported);

    public static bool IsCompatible(ProtocolRange module, ProtocolRange sidecar)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(sidecar);

        if (!TryParse(module.Version, out var mVersion) ||
            !TryParse(module.MinSupported, out var mMin) ||
            !TryParse(sidecar.Version, out var sVersion) ||
            !TryParse(sidecar.MinSupported, out var sMin))
        {
            return false;
        }

        return mMin <= sVersion && sMin <= mVersion;
    }

    public static bool IsCompatibleWithBackend(ProtocolRange sidecar) => IsCompatible(BackendRange, sidecar);

    private static bool TryParse(string? token, out int value)
    {
        return int.TryParse(token, out value) && value >= 0;
    }
}
