namespace Reeve.Application.Devices.ModelChanges;

public enum ModelChangeOrigin { Discovery, CapabilitiesChanged, Startup, SourceAttached, SourceRemoved, LastSourceRemoved, Rediscover, Failover, Collapse, MigrationOrObjectEdit }
public enum ModelChangePathKind { Unchanged, PersistOnly, Passthrough, Structural }
public sealed record ModelChangePathResult(ModelChangePathKind Kind, IReadOnlySet<string> ChangedKeys);

public static class ModelChangePath
{
    public static ModelChangePathResult Decide(ModelChangeOrigin origin, bool storedIsNull, DescriptorDiffResult diff)
    {
        var none = new HashSet<string>(StringComparer.Ordinal);
        if (origin is ModelChangeOrigin.Startup or ModelChangeOrigin.LastSourceRemoved or ModelChangeOrigin.Failover
            or ModelChangeOrigin.Collapse or ModelChangeOrigin.MigrationOrObjectEdit)
            return new(ModelChangePathKind.Unchanged, none);
        if (origin == ModelChangeOrigin.SourceAttached)
            return new(storedIsNull ? ModelChangePathKind.Unchanged : ModelChangePathKind.Structural, none);
        if (origin == ModelChangeOrigin.SourceRemoved) return new(ModelChangePathKind.Structural, none);
        if (storedIsNull || HasDelta(diff, DescriptorDeltaKind.DeviceTypeChanged)) return new(ModelChangePathKind.Structural, Keys(diff));
        var typeAssigned = HasDelta(diff, DescriptorDeltaKind.DeviceTypeAssigned);
        if (diff.AdoptionOnly) return new(ModelChangePathKind.PersistOnly, none);
        if (diff.CanonicallyEqual && !typeAssigned) return new(ModelChangePathKind.Unchanged, none);
        if (origin == ModelChangeOrigin.CapabilitiesChanged && !typeAssigned
            && !diff.Deltas.Any(x => x.Kind is DescriptorDeltaKind.ChannelAdded or DescriptorDeltaKind.ChannelRemoved
                or DescriptorDeltaKind.ChannelRenumbered or DescriptorDeltaKind.ChannelIdentityChanged
                or DescriptorDeltaKind.CapabilityKindChanged))
            return new(ModelChangePathKind.Passthrough, Keys(diff));
        return new(ModelChangePathKind.Structural, Keys(diff));
    }

    private static HashSet<string> Keys(DescriptorDiffResult diff)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in diff.Deltas.Where(x => x.Key is not null).Select(x => x.Key!))
        {
            keys.Add(key);
            if (Reeve.Application.Devices.Canonical.ChannelMemberKeys.TryParse(key, out var root, out _, out _)) keys.Add(Reeve.Application.Devices.Canonical.ChannelMemberKeys.ListKey(root));
        }

        return keys;
    }

    private static bool HasDelta(DescriptorDiffResult diff, DescriptorDeltaKind kind) => diff.Deltas.Any(x => x.Kind == kind);
}
