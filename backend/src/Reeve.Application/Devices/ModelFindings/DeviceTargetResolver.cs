using Reeve.Application.Devices.Canonical;
using System.Globalization;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Devices.Canonical.Generated;
using Reeve.Domain.Entities;

namespace Reeve.Application.Devices.ModelFindings;

public sealed record DeviceReference(
    string ObjectType,
    Guid ObjectId,
    string Reference,
    Guid DeviceId,
    string? CapabilityKey,
    int? ChannelNumber,
    int? ButtonIndex,
    DeviceReferenceKind Kind,
    DeviceCommandValue? StoredValue = null,
    string? ComparisonOperator = null,
    string? ExpectedUnit = null,
    string? StoredText = null);

public enum DeviceReferenceKind { StateRead, ButtonEvent, Write, ChannelLabel, Device }

public enum RevalidationMode
{
    Structural,
    Passthrough,
}

public sealed record DeviceModelFindingCandidate(string Code, FindingSeverity Severity);
public readonly record struct ChannelRenumberKey(string CapabilityKey, int OldNumber);

public static class ChannelRenumberKeys
{
    public static ChannelRenumberKey For(DeviceReference reference)
    {
        var key = reference.Kind == DeviceReferenceKind.ButtonEvent ? DeviceTargetResolver.ButtonListKey : reference.CapabilityKey;
        var number = reference.ChannelNumber ?? reference.ButtonIndex;
        if (key is not null && ChannelMemberKeys.TryParse(key, out var path, out var parsed, out _))
        {
            key = $"{path}.channels";
            number ??= parsed;
        }
        return new ChannelRenumberKey(key ?? string.Empty, number ?? -1);
    }
}

public static class DeviceTargetResolver
{
    public const string ButtonListKey = "scenecontroller.channels";

    public static DeviceModelFindingCandidate? Resolve(
        IReadOnlyList<DeviceSourceModel> sources,
        DeviceReference reference,
        RevalidationMode mode,
        IReadOnlyDictionary<ChannelRenumberKey, int?>? renumberedChannels = null,
        bool buttonListDropped = false)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(reference);
        if (reference.Kind == DeviceReferenceKind.Device) return null;

        var key = reference.CapabilityKey;
        var channelNumber = reference.ChannelNumber ?? reference.ButtonIndex;
        if (reference.Kind == DeviceReferenceKind.ButtonEvent
            && !buttonListDropped && !anySourceListsButtons(sources)) return null;
        var member = ChannelMemberDeclarations.IsOnMember;
        if (key is not null && ChannelMemberKeys.TryParse(key, out var path, out var parsedNumber, out var parsedMember))
        {
            key = $"{path}.channels";
            channelNumber ??= parsedNumber;
            member = parsedMember;
        }
        var renumberKey = ChannelRenumberKeys.For(reference);
        var descriptors = sources.Where(source => source.Descriptor is not null).Select(source => source.Descriptor!).ToArray();
        var hasSourceAwaitingDescription = sources.Any(source => source.AwaitingDescription);
        var write = reference.Kind == DeviceReferenceKind.Write;
        var candidates = new List<string>();

        foreach (var descriptor in descriptors)
        {
            var reason = ReasonOf(descriptor, reference, key, channelNumber, write, member);
            if (reason is null) return null;
            candidates.Add(reason);
        }

        if (descriptors.Length == 0)
        {
            candidates.Add(channelNumber.HasValue ? "device.channel.missing" : "device.capability.missing");
        }

        var code = channelNumber.HasValue
            && renumberedChannels?.ContainsKey(renumberKey) == true
            && candidates.Count > 0 && candidates.All(candidate => candidate == "device.channel.missing")
            ? "device.channel.renumbered"
            : DeviceTargetReason.Closest(candidates);
        var severity = mode == RevalidationMode.Passthrough || hasSourceAwaitingDescription
            ? FindingSeverity.Warning
            : FindingSeverity.Error;
        return new DeviceModelFindingCandidate(code, severity);
    }

    private static string? ReasonOf(
        CapabilityAvailabilityDescriptor descriptor,
        DeviceReference reference,
        string? key,
        int? channelNumber,
        bool write,
        string member)
    {
        if (!channelNumber.HasValue)
            return key is null ? DeviceModelFindingCodes.CapabilityMissing
                : DeviceTargetReason.For(descriptor, key, write,
                    capability => ValueFits(capability, reference, descriptor));
        var list = reference.Kind == DeviceReferenceKind.ButtonEvent
            ? descriptor.Capabilities.FirstOrDefault(item => item.Key == ButtonListKey)
            : key is null
            ? descriptor.Capabilities.FirstOrDefault(item => item.Kind == CapabilityKind.Channel
                && DeclaredChannelNumbersHelper.GetDeclaredNumbers(item)?.Contains(channelNumber.Value) == true)
            : descriptor.Capabilities.FirstOrDefault(item => string.Equals(item.Key, key, StringComparison.Ordinal));
        return DeviceTargetReason.ForChannel(list, channelNumber.Value, write, member,
            capability => ValueFits(capability, reference, descriptor));
    }

    private static bool anySourceListsButtons(IReadOnlyList<DeviceSourceModel> sources) =>
        sources.Any(source => source.Descriptor is not null
            && source.Descriptor.Capabilities.Any(capability => capability.Key == ButtonListKey));

    private static bool ValueFits(
        CapabilityAvailability capability,
        DeviceReference reference,
        CapabilityAvailabilityDescriptor descriptor)
    {
        var catalogueEntry = CanonicalCapabilityCatalog.All.TryGetValue(descriptor.DeviceType, out var catalog)
            ? catalog.FirstOrDefault(item => string.Equals(item.Key, capability.Key, StringComparison.Ordinal))
            : null;
        if (catalogueEntry is null && CanonicalPropertyKey.TryParseMember(capability.Key, out _, out _, out var memberEntry))
            catalogueEntry = memberEntry;

        var unit = capability.Unit ?? catalogueEntry?.Unit;
        if (reference.ExpectedUnit is not null && unit is not null
            && UnitSpelling.Differs(reference.ExpectedUnit, unit))
            return false;

        if (IsOrderingOperator(reference.ComparisonOperator)) return true;

        var value = reference.StoredValue ?? ParseStoredText(reference.StoredText, capability.Key, catalogueEntry);
        return value is null || CommandValueDomain.Fits(value, catalogueEntry, capability);
    }

    private static bool IsOrderingOperator(string? comparisonOperator) =>
        comparisonOperator?.Trim() is { } trimmed
        && (string.Equals(trimmed, "gt", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "gte", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "lt", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "lte", StringComparison.OrdinalIgnoreCase));

    private static DeviceCommandValue? ParseStoredText(string? text, string key, CanonicalCapabilityDescriptor? catalogueEntry) =>
        text is null ? null : catalogueEntry?.Kind switch
        {
            CapabilityKind.Enum => DeviceCommandValue.Enum(key, text),
            CapabilityKind.Number when double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                => DeviceCommandValue.Number(key, number),
            _ => null,
        };
}
