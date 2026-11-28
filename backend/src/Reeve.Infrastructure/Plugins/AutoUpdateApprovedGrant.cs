using Reeve.Application.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

internal static class AutoUpdateApprovedGrant
{
    internal const string DeviceTypesNeedChoiceReason = PluginAnomalyCodes.DeviceTypesNeedChoice;
    internal const string ApprovalOutdatedReason = "approval_outdated";

    internal static IReadOnlyList<string> Codes(
        IReadOnlyCollection<string> grantedCodes,
        PluginManifestPermissions? installed,
        PluginManifestPermissions candidate)
    {
        var baseline = new HashSet<string>(installed?.Codes ?? candidate.Codes, StringComparer.Ordinal);
        return grantedCodes
            .Concat(candidate.Codes.Where(code => !baseline.Contains(code)))
            .Concat(candidate.RequiredCodes)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    internal static void EnsureParkListedForcedCodes(
        IReadOnlyCollection<string> grantedCodes,
        PluginManifestPermissions candidate,
        IReadOnlyCollection<string> parkedMissingRequired)
    {
        var unlisted = candidate.RequiredCodes
            .Where(code => !grantedCodes.Contains(code, StringComparer.Ordinal)
                && !parkedMissingRequired.Contains(code, StringComparer.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (unlisted.Count > 0)
            throw new PluginInstallFailedException(ApprovalOutdatedReason,
                $"The grant no longer holds {string.Join(", ", unlisted)}, which the release requires and the parked approval did not list. "
                + "Grant them on the plugin's permissions page, or update the plugin manually.");
    }

    internal static IReadOnlyList<string> DeviceTypes(
        IReadOnlyCollection<string> grantedTypes,
        PluginManifestPermissions? installed,
        PluginManifestPermissions candidate)
    {
        var carried = UnattendedDeviceTypes(grantedTypes, installed, candidate)
            ?? throw new PluginInstallFailedException(DeviceTypesNeedChoiceReason, installed is null
                ? "The installed release's manifest is not available, so the approval cannot tell which device types the plugin runs with. "
                    + "Choose the device types with a manual update."
                : "The release asks for every device type and the grant holds none of the types the installed release asked for, which an all-types request cannot keep. "
                    + "Choose the device types with a manual update.");
        if (installed is null || !PluginPermissions.DeclaresDeviceScopedCode(candidate.Codes))
            return carried;

        var baseline = Names(installed.DeviceTypeNames);
        var requested = Names(candidate.DeviceTypeNames);
        if (baseline.Count == 0)
            return carried;
        if (requested.Count == 0)
            return baseline.All(carried.Contains) ? [] : carried;
        return carried.Concat(requested.Where(type => !baseline.Contains(type))).Distinct(StringComparer.Ordinal).ToList();
    }

    internal static IReadOnlyList<string>? UnattendedDeviceTypes(
        IReadOnlyCollection<string> grantedTypes,
        PluginManifestPermissions? installed,
        PluginManifestPermissions candidate)
    {
        var granted = Names(grantedTypes);
        if (!PluginPermissions.DeclaresDeviceScopedCode(candidate.Codes))
            return granted;
        if (installed is null)
            return null;

        var baseline = Names(installed.DeviceTypeNames);
        var requested = Names(candidate.DeviceTypeNames);
        if (baseline.Count == 0)
            return granted.Count > 0 ? granted : requested;

        var kept = granted.Where(baseline.Contains).ToList();
        return kept.Count > 0 || requested.Count > 0 ? kept : null;
    }

    internal static PluginUpdateAnomaly DeviceTypesNeedChoice(PluginManifestPermissions? installed, PluginManifestPermissions candidate)
    {
        var requested = Names(candidate.DeviceTypeNames);
        return new PluginUpdateAnomaly(PluginAnomalyCodes.DeviceTypesNeedChoice, PluginAnomalySeverity.Warning,
            installed is null ? null : NoDeviceTypes,
            requested.Count == 0 ? AllDeviceTypes : string.Join(",", requested));
    }

    private const string NoDeviceTypes = "none";
    private const string AllDeviceTypes = "all";

    private static IReadOnlyList<string> Names(IReadOnlyCollection<string> types)
        => PluginDeviceTypeScope.FromNames(types).ToNames().Distinct(StringComparer.Ordinal).ToList();
}
