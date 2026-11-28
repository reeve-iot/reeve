using System.Collections.Immutable;

namespace Reeve.Infrastructure.Plugins.Runtime;

[Flags]
public enum BootOnlyPartKinds
{
    None = 0,
    WorkflowBlocks = 2,
    Triggers = 4,
    AlertSubscribers = 8,
    Registrations = WorkflowBlocks | Triggers | AlertSubscribers,
}

public sealed class BootOnlyParts
{
    private static readonly BootOnlyPartKinds[] SingleKinds =
    [
        BootOnlyPartKinds.WorkflowBlocks,
        BootOnlyPartKinds.Triggers,
        BootOnlyPartKinds.AlertSubscribers,
    ];

    private readonly ImmutableDictionary<BootOnlyPartKinds, string?> _versions;

    private BootOnlyParts(ImmutableDictionary<BootOnlyPartKinds, string?> versions) => _versions = versions;

    public static BootOnlyParts None { get; } = new(ImmutableDictionary<BootOnlyPartKinds, string?>.Empty);

    public static BootOnlyParts At(BootOnlyPartKinds kinds, string? version) => None.With(kinds, version);

    public BootOnlyPartKinds Loaded => _versions.Keys.Aggregate(BootOnlyPartKinds.None, (all, kind) => all | kind);

    public BootOnlyParts With(BootOnlyPartKinds kinds, string? version) =>
        new(_versions.SetItems(SinglesOf(kinds).Select(kind => KeyValuePair.Create(kind, version))));

    public BootOnlyParts Without(BootOnlyPartKinds kinds) => new(_versions.RemoveRange(SinglesOf(kinds)));

    public bool TryGetVersion(BootOnlyPartKinds kind, out string? version) => _versions.TryGetValue(kind, out version);

    public BootOnlyPartKinds BehindOf(BootOnlyPartKinds declared, string? version) =>
        SinglesOf(declared | Loaded)
            .Where(kind => !_versions.TryGetValue(kind, out var loaded) || !string.Equals(loaded, version, StringComparison.Ordinal))
            .Aggregate(BootOnlyPartKinds.None, (all, kind) => all | kind);

    private static IEnumerable<BootOnlyPartKinds> SinglesOf(BootOnlyPartKinds kinds) =>
        SingleKinds.Where(kind => kinds.HasFlag(kind));
}

public readonly record struct BootOnlyPartsVerdict(bool Pending, BootOnlyPartKinds NamedKinds);

public static class BootOnlyPartsFunction
{
    public static BootOnlyPartsVerdict Decide(BootOnlyPartKinds declared, BootOnlyParts? loaded, string? version)
    {
        var behind = (loaded ?? BootOnlyParts.None).BehindOf(declared, version);
        return new BootOnlyPartsVerdict(behind != BootOnlyPartKinds.None, behind & declared);
    }
}
