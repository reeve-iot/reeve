namespace Reeve.Infrastructure.Plugins.Runtime;

using System.Collections.Concurrent;

public sealed class NativeBootLedger
{
    private readonly Dictionary<string, string?> _factoryVersions = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, BootOnlyParts> _bootOnlyParts = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<BootOccurrence> _occurrences = [];
    private readonly Dictionary<string, string?> _typesWithoutFactory = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyDictionary<string, string?> FactoryVersions => _factoryVersions;

    internal void RecordFactory(string pluginTypeId, string? version) => _factoryVersions[pluginTypeId] = version;


    internal void RecordPartsLoaded(string pluginTypeId, BootOnlyPartKinds kinds, string? version) =>
        _bootOnlyParts.AddOrUpdate(
            pluginTypeId,
            static (_, entry) => BootOnlyParts.At(entry.Kinds, entry.Version),
            static (_, parts, entry) => parts.With(entry.Kinds, entry.Version),
            (Kinds: kinds, Version: version));

    internal void RecordPartsUnloaded(string pluginTypeId, BootOnlyPartKinds kinds) =>
        _bootOnlyParts.AddOrUpdate(
            pluginTypeId,
            static (_, _) => BootOnlyParts.None,
            static (_, parts, removed) => parts.Without(removed),
            kinds);

    public IReadOnlyList<BootOccurrence> Occurrences => _occurrences;

    public IReadOnlyDictionary<string, string?> TypesWithoutFactory => _typesWithoutFactory;

    internal void RecordOccurrence(string pluginTypeId, string? version, string reason) =>
        _occurrences.Add(new BootOccurrence(pluginTypeId, version, reason));

    internal void RecordNoFactory(string pluginTypeId, string? version) => _typesWithoutFactory[pluginTypeId] = version;

    public BootOnlyParts? BootOnlyPartsOf(string pluginTypeId) => _bootOnlyParts.GetValueOrDefault(pluginTypeId);
}

public sealed record BootOccurrence(string PluginTypeId, string? Version, string Reason);
