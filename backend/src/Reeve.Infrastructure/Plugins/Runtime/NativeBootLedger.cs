namespace Reeve.Infrastructure.Plugins.Runtime;

using System.Collections.Concurrent;
using System.Runtime.Loader;

public sealed class NativeBootLedger
{
    private readonly Dictionary<string, string?> _factoryVersions = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, BootOnlyParts> _bootOnlyParts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string?> _bootOnlyPartContextVersions = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, WeakReference<AssemblyLoadContext>> _bootOnlyPartContexts = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<BootOccurrence> _occurrences = [];
    private readonly Dictionary<string, string?> _typesWithoutFactory = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyDictionary<string, string?> FactoryVersions => _factoryVersions;
    public IReadOnlyDictionary<string, string?> BootOnlyPartVersions => _bootOnlyPartContextVersions;

    public IReadOnlyDictionary<string, AssemblyLoadContext> BootOnlyPartContexts => new LiveContexts(_bootOnlyPartContexts);


    internal void RecordFactory(string pluginTypeId, string? version) => _factoryVersions[pluginTypeId] = version;


    internal void RecordBootOnlyParts(
        string pluginTypeId, BootOnlyPartKinds kinds, string? version, AssemblyLoadContext? context = null)
    {
        RecordPartsLoaded(pluginTypeId, kinds, version);
        _bootOnlyPartContextVersions[pluginTypeId] = version;
        _bootOnlyPartContexts[pluginTypeId] = new WeakReference<AssemblyLoadContext>(context ?? AssemblyLoadContext.Default);
    }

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

internal sealed class LiveContexts(ConcurrentDictionary<string, WeakReference<AssemblyLoadContext>> contexts)
    : IReadOnlyDictionary<string, AssemblyLoadContext>
{
    private IEnumerable<KeyValuePair<string, AssemblyLoadContext>> Alive()
    {
        foreach (var (key, reference) in contexts)
            if (reference.TryGetTarget(out var context))
                yield return KeyValuePair.Create(key, context);
    }

    public AssemblyLoadContext this[string key] =>
        TryGetValue(key, out var context) ? context : throw new KeyNotFoundException(key);

    public IEnumerable<string> Keys => Alive().Select(entry => entry.Key);
    public IEnumerable<AssemblyLoadContext> Values => Alive().Select(entry => entry.Value);
    public int Count => Alive().Count();
    public bool ContainsKey(string key) => TryGetValue(key, out _);

    public bool TryGetValue(string key, out AssemblyLoadContext value)
    {
        if (contexts.TryGetValue(key, out var reference) && reference.TryGetTarget(out var context))
        {
            value = context;
            return true;
        }

        value = null!;
        return false;
    }

    public IEnumerator<KeyValuePair<string, AssemblyLoadContext>> GetEnumerator() => Alive().GetEnumerator();
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}
