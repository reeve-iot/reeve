using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Infrastructure.Devices;

internal static class RawPropertyKeys
{
    public static bool AnyWritable(IEnumerable<string> controllableCapabilityKeys, IEnumerable<CanonicalUnmappedProperty>? unmapped) =>
        controllableCapabilityKeys.Any() || (unmapped?.Any(property => property.Writable) ?? false);

    public static IReadOnlyCollection<string> Unsupported(
        IEnumerable<string> keys,
        IEnumerable<string> controllableCapabilityKeys,
        IEnumerable<CanonicalUnmappedProperty>? unmapped)
    {
        var controllable = controllableCapabilityKeys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var writableUnmapped = (unmapped ?? [])
            .Where(property => property.Writable)
            .Select(property => property.Key)
            .ToHashSet(StringComparer.Ordinal);
        return keys.Where(key => !controllable.Contains(key) && !writableUnmapped.Contains(key)).ToArray();
    }
}
