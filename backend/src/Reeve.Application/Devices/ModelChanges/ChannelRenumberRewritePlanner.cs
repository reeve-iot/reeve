using Reeve.Application.Devices.Canonical;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Application.Devices.ModelChanges;

public sealed record ChannelReferenceRewrite(DeviceReference Reference, int OldNumber, int NewNumber, string? NewCapabilityKey);

public static class ChannelRenumberRewritePlanner
{
    public static IReadOnlyList<ChannelReferenceRewrite> Plan(
        Guid deviceId,
        IReadOnlyDictionary<ChannelRenumberKey, int?> renumbered,
        IReadOnlyList<CapabilityAvailabilityDescriptor?> perSource,
        IReadOnlyList<DeviceReference> references)
    {
        ArgumentNullException.ThrowIfNull(renumbered);
        ArgumentNullException.ThrowIfNull(perSource);
        ArgumentNullException.ThrowIfNull(references);
        var shared = renumbered.Where(e => e.Value is not null).GroupBy(e => (e.Key.CapabilityKey, e.Value))
            .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        var labelSlots = references.Where(r => r.DeviceId == deviceId && r.Kind == DeviceReferenceKind.ChannelLabel)
            .Select(ChannelRenumberKeys.For).ToHashSet();
        var plan = new List<ChannelReferenceRewrite>();
        foreach (var reference in references)
        {
            if (reference.DeviceId != deviceId) continue;
            var key = ChannelRenumberKeys.For(reference);
            if (!renumbered.TryGetValue(key, out var target) || target is not { } newNumber) continue;
            if (shared.Contains((key.CapabilityKey, target))) continue;
            if (Declared(perSource, key.CapabilityKey, key.OldNumber) || !Declared(perSource, key.CapabilityKey, newNumber)) continue;
            if (reference.Kind == DeviceReferenceKind.ChannelLabel && labelSlots.Contains(key with { OldNumber = newNumber })) continue;
            plan.Add(new(reference, key.OldNumber, newNumber, Rekey(reference.CapabilityKey, key.OldNumber, newNumber)));
        }
        return plan;
    }

    private static bool Declared(IReadOnlyList<CapabilityAvailabilityDescriptor?> perSource, string capabilityKey, int number)
        => perSource.Any(descriptor => descriptor?.Capabilities.Any(capability =>
            capability.Kind == CapabilityKind.Channel
            && string.Equals(capability.Key, capabilityKey, StringComparison.Ordinal)
            && DeclaredChannelNumbersHelper.GetDeclaredNumbers(capability)?.Contains(number) == true) == true);

    private static string? Rekey(string? capabilityKey, int oldNumber, int newNumber)
        => capabilityKey is not null
            && ChannelMemberKeys.TryParse(capabilityKey, out var path, out var parsed, out var member) && parsed == oldNumber
            ? CanonicalPropertyKey.Format(path, newNumber, member)
            : null;
}
