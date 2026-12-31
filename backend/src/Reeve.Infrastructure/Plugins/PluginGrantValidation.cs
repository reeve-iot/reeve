using Reeve.Application.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

internal static class PluginGrantValidation
{
    public sealed record ValidatedGrant(
        IReadOnlyList<string> Codes,
        IReadOnlyList<string> DeviceTypes,
        IReadOnlyList<string> Hosts);

    public static ValidatedGrant Validate(
        PluginManifestPermissions requested,
        IReadOnlyList<string>? desiredCodes,
        IReadOnlyList<string>? desiredDeviceTypes,
        IReadOnlyList<string>? desiredHosts,
        IReadOnlyList<string>? currentlyGrantedCodes = null)
    {
        var requestedCodes = new HashSet<string>(requested.Codes, StringComparer.Ordinal);
        foreach (var code in desiredCodes ?? Array.Empty<string>())
            if (!requestedCodes.Contains(code))
                throw new ArgumentException($"Permission '{code}' is not requested by this plugin and cannot be granted.");

        var desiredTypes = GrantableDeviceTypes(requested, desiredDeviceTypes);

        var requestedHosts = new HashSet<string>(requested.Hosts, StringComparer.OrdinalIgnoreCase);
        foreach (var h in desiredHosts ?? Array.Empty<string>())
            if (!requestedHosts.Contains(h))
                throw new ArgumentException($"Host '{h}' is not requested by this plugin and cannot be granted.");

        var hostScope = PluginHostScope.Clamp(desiredHosts ?? Array.Empty<string>(), requested.Hosts);
        var grantedHosts = hostScope.AllowAnyHost
            ? new List<string> { PluginHostScope.AnyHostToken }
            : hostScope.Tokens.ToList();

        var desiredSet = new HashSet<string>(desiredCodes ?? Array.Empty<string>(), StringComparer.Ordinal);
        var withheld = requested.RequiredCodes
            .Distinct(StringComparer.Ordinal)
            .Where(c => !desiredSet.Contains(c))
            .Where(c => currentlyGrantedCodes is null
                || currentlyGrantedCodes.Contains(c, StringComparer.Ordinal))
            .ToList();
        if (withheld.Count > 0)
            throw new PluginRequiredPermissionsWithheldException(withheld);

        return new ValidatedGrant(
            (desiredCodes ?? Array.Empty<string>()).Distinct(StringComparer.Ordinal).ToList(),
            desiredTypes.Distinct(StringComparer.Ordinal).ToList(),
            grantedHosts);
    }

    private static IEnumerable<string> GrantableDeviceTypes(
        PluginManifestPermissions requested,
        IReadOnlyList<string>? desiredDeviceTypes)
    {
        var requestedTypes = new HashSet<string>(
            PluginDeviceTypeScope.FromNames(requested.DeviceTypeNames).ToNames(), StringComparer.Ordinal);
        foreach (var name in desiredDeviceTypes ?? Array.Empty<string>())
            if (!PluginDeviceTypeScope.TryParseName(name, out _))
                throw new ArgumentException($"Device type '{name}' is not a device type and cannot be granted.");

        var desiredTypes = PluginDeviceTypeScope.FromNames(desiredDeviceTypes ?? Array.Empty<string>()).ToNames();
        if (requestedTypes.Count > 0)
            foreach (var t in desiredTypes)
                if (!requestedTypes.Contains(t))
                    throw new ArgumentException($"Device type '{t}' is not requested by this plugin and cannot be granted.");

        return desiredTypes;
    }
}
