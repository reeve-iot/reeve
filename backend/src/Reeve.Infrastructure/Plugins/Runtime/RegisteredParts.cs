using System.Collections.Immutable;

namespace Reeve.Infrastructure.Plugins.Runtime;

[Flags]
public enum PluginPartKinds
{
    None = 0,
    WorkflowBlocks = 2,
    Triggers = 4,
    AlertSubscribers = 8,
    Registrations = WorkflowBlocks | Triggers | AlertSubscribers,
}

public sealed class RegisteredParts
{
    private static readonly PluginPartKinds[] SingleKinds =
    [
        PluginPartKinds.WorkflowBlocks,
        PluginPartKinds.Triggers,
        PluginPartKinds.AlertSubscribers,
    ];

    private readonly ImmutableDictionary<PluginPartKinds, string?> _versions;

    private RegisteredParts(ImmutableDictionary<PluginPartKinds, string?> versions) => _versions = versions;

    public static RegisteredParts None { get; } = new(ImmutableDictionary<PluginPartKinds, string?>.Empty);

    public static RegisteredParts At(PluginPartKinds kinds, string? version) => None.With(kinds, version);

    public PluginPartKinds Loaded => _versions.Keys.Aggregate(PluginPartKinds.None, (all, kind) => all | kind);

    public RegisteredParts With(PluginPartKinds kinds, string? version) =>
        new(_versions.SetItems(SinglesOf(kinds).Select(kind => KeyValuePair.Create(kind, version))));

    public RegisteredParts Without(PluginPartKinds kinds) => new(_versions.RemoveRange(SinglesOf(kinds)));

    public bool TryGetVersion(PluginPartKinds kind, out string? version) => _versions.TryGetValue(kind, out version);

    public PluginPartKinds BehindOf(PluginPartKinds declared, string? version) =>
        SinglesOf(declared | Loaded)
            .Where(kind => !_versions.TryGetValue(kind, out var loaded) || !string.Equals(loaded, version, StringComparison.Ordinal))
            .Aggregate(PluginPartKinds.None, (all, kind) => all | kind);

    private static IEnumerable<PluginPartKinds> SinglesOf(PluginPartKinds kinds) =>
        SingleKinds.Where(kind => kinds.HasFlag(kind));
}
