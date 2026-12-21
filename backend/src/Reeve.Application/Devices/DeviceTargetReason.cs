using Reeve.Application.Devices.Canonical;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Devices.Canonical.Generated;

namespace Reeve.Application.Devices;

public static class DeviceTargetReason
{
    private static readonly string[] Precedence =
    [
        DeviceModelFindingCodes.CapabilityControllabilityLost,
        DeviceModelFindingCodes.CapabilityValueDomainChanged,
        DeviceModelFindingCodes.CapabilityKindChanged,
        DeviceModelFindingCodes.CapabilityMissing,
        DeviceModelFindingCodes.ChannelMissing,
    ];

    public static string? For(CapabilityAvailabilityDescriptor? descriptor, string key, bool write, Func<CapabilityAvailability, bool>? valueFits = null)
    {
        ArgumentNullException.ThrowIfNull(key);
        var capabilities = descriptor?.Capabilities ?? [];

        if (ChannelMemberKeys.TryParse(key, out var path, out var number, out var member))
            return ForChannel(Find(capabilities, ChannelMemberKeys.ListKey(path)), number, write, member, valueFits);

        var capability = Find(capabilities, key);
        if (capability is null) return DeviceModelFindingCodes.CapabilityMissing;
        if (descriptor is not null && CanonicalCapabilityCatalog.All.TryGetValue(descriptor.DeviceType, out var catalog)
            && catalog.FirstOrDefault(item => string.Equals(item.Key, key, StringComparison.Ordinal)) is { } expected
            && expected.Kind != capability.Kind)
            return DeviceModelFindingCodes.CapabilityKindChanged;
        if (write && !capability.Controllable) return DeviceModelFindingCodes.CapabilityControllabilityLost;
        return valueFits is null || valueFits(capability) ? null : DeviceModelFindingCodes.CapabilityValueDomainChanged;
    }

    public static string? ForChannel(CapabilityAvailability? list, int number, bool write, string member = ChannelMemberDeclarations.IsOnMember,
        Func<CapabilityAvailability, bool>? valueFits = null)
    {
        if (list is null || list.Kind != CapabilityKind.Channel
            || DeclaredChannelNumbersHelper.GetDeclaredNumbers(list)?.Contains(number) != true)
            return DeviceModelFindingCodes.ChannelMissing;

        if (!ChannelMemberDeclarations.IsDeclared(list, number, member)) return DeviceModelFindingCodes.CapabilityMissing;
        if (write && !ChannelMemberDeclarations.IsControllable(list, number, member))
            return DeviceModelFindingCodes.CapabilityControllabilityLost;

        var key = $"{list.Key}[{number}].{member}";
        if (valueFits is null || !CanonicalPropertyKey.TryParseMember(key, out _, out _, out var memberEntry)) return null;
        return valueFits(ChannelMemberDeclarations.Instance(list, number, member, key, memberEntry))
            ? null
            : DeviceModelFindingCodes.CapabilityValueDomainChanged;
    }

    public static string Closest(IReadOnlyCollection<string> reasons) => Precedence.First(reasons.Contains);

    private static CapabilityAvailability? Find(IReadOnlyList<CapabilityAvailability> capabilities, string key) =>
        capabilities.FirstOrDefault(item => string.Equals(item.Key, key, StringComparison.Ordinal));
}
