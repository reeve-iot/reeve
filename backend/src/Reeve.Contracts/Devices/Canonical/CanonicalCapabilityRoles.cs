using Reeve.Contracts.Devices.Canonical.Generated;

namespace Reeve.Contracts.Devices.Canonical;

/// <summary>Looks a canonical capability key up in the generated catalogue, across device types.</summary>
public static class CanonicalCapabilityRoles
{
    private static readonly Lazy<IReadOnlyDictionary<string, CanonicalCapabilityDescriptor>> ByKey = new(() =>
    {
        var map = new Dictionary<string, CanonicalCapabilityDescriptor>(StringComparer.Ordinal);
        foreach (var descriptor in CanonicalCapabilityCatalog.All.Values.SelectMany(list => list))
        {
            map.TryAdd(descriptor.Key, descriptor);
        }

        return map;
    });

    /// <summary>The catalogue entry of a canonical key; false for a channel member or a key the catalogue does not declare.</summary>
    public static bool TryGetDescriptor(string key, out CanonicalCapabilityDescriptor descriptor)
    {
        var found = ByKey.Value.TryGetValue(key, out var entry);
        descriptor = entry!;
        return found;
    }

    /// <summary>The declared role, else <see cref="CapabilityRole.Control"/> when the instance can be commanded and
    /// <see cref="CapabilityRole.Reading"/> when it cannot. Controllability is per instance, so it cannot live in the catalogue.</summary>
    public static CapabilityRole Resolve(string key, bool controllable) =>
        TryGetDescriptor(key, out var descriptor) && descriptor.Role is { } declared
            ? declared
            : controllable ? CapabilityRole.Control : CapabilityRole.Reading;

    /// <summary>As <see cref="Resolve"/>, but null for a key the catalogue does not declare: such a raw property has no
    /// declared meaning, so no tier is claimed for it.</summary>
    public static CapabilityRole? ResolveCanonical(string key, bool controllable) =>
        TryGetDescriptor(key, out _) ? Resolve(key, controllable) : null;

    /// <summary>Whether the key is a per-channel state of a multi-channel device (a declared Channel capability or a channel member).</summary>
    public static bool IsChannelState(string key) =>
        CanonicalPropertyKey.TryParse(key, out _, out _, out _)
        || (TryGetDescriptor(key, out var descriptor) && descriptor.Kind == CapabilityKind.Channel);
}
