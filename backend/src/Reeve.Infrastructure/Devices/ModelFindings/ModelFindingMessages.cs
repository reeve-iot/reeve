using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Devices.Canonical.Generated;

namespace Reeve.Infrastructure.Devices.ModelFindings;

internal static class ModelFindingMessages
{
    private const int MaximumLength = 512;

    public static string Replaced(string? deviceName, bool replacementExists) => Bound(replacementExists
        ? $"Device {Quote(deviceName)} was replaced by a device of another type."
        : $"Device {Quote(deviceName)} was replaced, but the replacement was removed.");

    public static string LabelOrphaned(DeviceReference reference, DeviceModelScanInput input) => Bound(
        $"The saved label of {Subject(reference, input)} refers to a channel that is no longer declared.");

    public static string Candidate(string code, DeviceReference reference, DeviceModelScanInput input) => Bound(code switch
    {
        "device.channel.missing" => Sentence($"{Subject(reference, input)} is no longer declared."),
        "device.channel.renumbered" => Sentence(RenumberedPredicate(reference, input)),
        "device.capability.controllability-lost" => Sentence($"{Subject(reference, input)} is no longer controllable."),
        "device.capability.value-domain-changed" when reference.ExpectedUnit is { } unit =>
            $"The meter's unit '{unit}' does not match {DeclaredUnits(reference, input)}, which {Subject(reference, input)} reports.",
        "device.capability.value-domain-changed" => $"The stored value for {Subject(reference, input)} is outside what the device now accepts.",
        "device.capability.kind-changed" => Sentence($"{Subject(reference, input)} changed kind."),
        _ => Sentence($"{Subject(reference, input)} is no longer declared."),
    });

    private static string DeclaredUnits(DeviceReference reference, DeviceModelScanInput input)
    {
        var units = input.Descriptors.Where(descriptor => descriptor is not null).SelectMany(descriptor =>
                descriptor!.Capabilities.Where(capability => capability.Key == reference.CapabilityKey)
                    .Select(capability => capability.Unit ?? CatalogueUnit(descriptor.DeviceType, capability.Key)))
            .OfType<string>().Distinct().Select(unit => $"'{unit}'").ToArray();
        return units.Length == 0 ? "the unit" : string.Join(" or ", units);
    }

    private static string? CatalogueUnit(DeviceType type, string key) =>
        CanonicalCapabilityCatalog.All.TryGetValue(type, out var catalog) ? catalog.FirstOrDefault(entry => entry.Key == key)?.Unit : null;

    private static string RenumberedPredicate(DeviceReference reference, DeviceModelScanInput input)
    {
        var subject = Subject(reference, input);
        var key = ChannelRenumberKeys.For(reference);
        if (input.Renumbered is { } renumbered && renumbered.TryGetValue(key, out var newNumber))
            return newNumber is null ? $"{subject} was replaced." : $"{subject} moved to number {newNumber}.";
        return $"{subject} changed number.";
    }

    private static string Subject(DeviceReference reference, DeviceModelScanInput input)
    {
        var device = $"device {Quote(input.DeviceName)}";
        var key = ChannelRenumberKeys.For(reference);
        if (key.OldNumber < 0)
            return reference.CapabilityKey is { Length: > 0 } capability ? $"capability '{capability}' of {device}" : device;
        var noun = reference.Kind == DeviceReferenceKind.ButtonEvent ? "button" : "channel";
        var label = LabelOf(reference, key, input);
        return label is null ? $"{noun} {key.OldNumber} of {device}" : $"{noun} {key.OldNumber} ({label}) of {device}";
    }

    public static string? LabelFor(DeviceReference reference, DeviceModelScanInput input)
    {
        var key = ChannelRenumberKeys.For(reference);
        return key.OldNumber < 0 ? null : LabelOf(reference, key, input);
    }

    private static string? LabelOf(DeviceReference reference, ChannelRenumberKey key, DeviceModelScanInput input)
    {
        if (Known(input.OperatorChannelLabels, key) is { } named) return named;
        if (Known(input.PriorChannelLabels, key) is { } before) return before;
        foreach (var descriptor in input.Descriptors)
            foreach (var capability in descriptor?.Capabilities ?? [])
            {
                if (capability.Kind != CapabilityKind.Channel || !string.Equals(capability.Key, key.CapabilityKey, StringComparison.OrdinalIgnoreCase)) continue;
                var label = CanonicalDescriptor.ReadChannels(capability).FirstOrDefault(channel => channel.Number == key.OldNumber)?.Label;
                if (!string.IsNullOrWhiteSpace(label)) return label;
            }
        if (input.OpenFindingLabels is { } open
            && open.TryGetValue(new DeviceModelReferenceKey(reference.ObjectType, reference.ObjectId, reference.Reference), out var held)
            && !string.IsNullOrWhiteSpace(held)) return held;
        return null;
    }

    private static string? Known(IReadOnlyDictionary<ChannelRenumberKey, string>? labels, ChannelRenumberKey key) =>
        labels is not null && labels.TryGetValue(key, out var label) && !string.IsNullOrWhiteSpace(label) ? label : null;

    private static string Quote(string? name) => string.IsNullOrWhiteSpace(name) ? "(unnamed)" : $"'{name}'";

    private static string Sentence(string text) => char.ToUpperInvariant(text[0]) + text[1..];

    private static string Bound(string text)
    {
        if (text.Length <= MaximumLength) return text;
        var cut = MaximumLength - 1;
        if (char.IsHighSurrogate(text[cut - 1])) cut--;
        return text[..cut] + "…";
    }
}
