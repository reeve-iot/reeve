using Reeve.Domain.Workloads;
using Reeve.Workloads.Abstractions.Domain;

namespace Reeve.Infrastructure.Workloads.Consent;

public static class PrivilegedWideningJudge
{
    private const string CapabilityPrefix = "capability.";

    private static readonly HashSet<string> WideningCodes = new HashSet<string>(StringComparer.Ordinal)
    {
        ConsentPrivilegeCodes.Privileged,
        ConsentPrivilegeCodes.HostNetwork,
        ConsentPrivilegeCodes.HostDbus,
        ConsentPrivilegeCodes.TunDevice,
        ConsentPrivilegeCodes.Device,
        ConsentPrivilegeCodes.DeviceResource,
        ConsentPrivilegeCodes.DeviceGroup,
        ConsentPrivilegeCodes.HostPath,
        ConsentPrivilegeCodes.AppArmorProfile,
        ConsentPrivilegeCodes.NetworkModeOperatorNetwork,
        ConsentPrivilegeCodes.NetworkUnfiltered,
    };

    private static readonly IReadOnlyDictionary<string, string?> NoParameters =
        new Dictionary<string, string?>(StringComparer.Ordinal);

    public static bool IsPrivilegedWidening(string? code)
        => code is not null
            && (WideningCodes.Contains(code) || code.StartsWith(CapabilityPrefix, StringComparison.Ordinal));

    public static bool Widens(WorkloadPrivilegeRequirements requirements)
    {
        ArgumentNullException.ThrowIfNull(requirements);
        return ConsentPrivilegeCatalog.Project(requirements, NoParameters)
            .Any(item => IsPrivilegedWidening(item.Code));
    }

    public static bool Widens(ConsentedDeploymentProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return profile.Workloads.Values.Any(Widens);
    }
}
