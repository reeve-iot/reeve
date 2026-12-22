using System.Collections.Frozen;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.Cluster;

public sealed record PluginTypeEntry(
    string TypeId, Guid? RepositoryId, string? InstalledVersion, string? ArtifactSha256, DateTimeOffset? UninstalledUtc)
{
    public bool IsInstalled => InstalledVersion is not null;
}

public sealed class PluginTypeState(FrozenDictionary<string, PluginTypeEntry> types)
{
    public FrozenDictionary<string, PluginTypeEntry> Types => types;

    public static string Fold(string pluginTypeId) => pluginTypeId.Trim().ToLowerInvariant();

    public static bool Uninstalled(PluginTypeEntry? entry) => entry is { IsInstalled: false };

    public static bool Offers(PluginTypeEntry? entry, RegisteredFactory? registered) =>
        entry is null || (entry.IsInstalled && RegisteredAt(registered, entry.InstalledVersion));

    public static IEnumerable<IPluginFactory> OfferedFactories(PluginRegistry registry, PluginTypeState? state) =>
        registry.GetAll().Where(factory => Offers(
            state?.Types.GetValueOrDefault(Fold(factory.PluginTypeId)),
            registry.FindRegistered(factory.PluginTypeId)));

    public static bool RegisteredAt(RegisteredFactory? registered, string? installedVersion) =>
        registered is { } r && (r.Version is null || string.Equals(r.Version, installedVersion, StringComparison.Ordinal));

    public static PluginTypeState Build(
        IReadOnlyList<PluginInstallation> installations,
        IReadOnlyList<(string TypeId, DateTimeOffset UninstalledUtc)> confirmedUninstalls,
        PluginTypeState? previous)
    {
        var entries = new Dictionary<string, PluginTypeEntry>(StringComparer.Ordinal);
        foreach (var group in installations.GroupBy(i => Fold(i.PluginTypeId)))
        {
            var picked = PluginInstallationPrecedence.Pick(group, group.Key);
            if (picked is null || string.IsNullOrWhiteSpace(picked.InstalledVersion))
                continue;

            entries[group.Key] = new PluginTypeEntry(
                picked.PluginTypeId.Trim(), picked.RepositoryId, picked.InstalledVersion.Trim(), picked.ArtifactSha256, null);
        }

        foreach (var (typeId, uninstalledUtc) in confirmedUninstalls)
        {
            var key = Fold(typeId);
            if (!entries.ContainsKey(key))
                entries[key] = new PluginTypeEntry(typeId.Trim(), null, null, null, uninstalledUtc);
        }

        if (previous is not null)
        {
            foreach (var key in entries.Keys.ToArray())
            {
                if (previous.Types.TryGetValue(key, out var old) && old == entries[key])
                    entries[key] = old;
            }
        }

        return previous is not null && previous.Types.Count == entries.Count
            && entries.All(entry => ReferenceEquals(previous.Types.GetValueOrDefault(entry.Key), entry.Value))
            ? previous
            : new PluginTypeState(entries.ToFrozenDictionary(StringComparer.Ordinal));
    }
}
