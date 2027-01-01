using System.Collections.Frozen;
using Reeve.Domain.Entities;
using SignatureStatus = Reeve.Domain.Entities.SignatureStatus;

namespace Reeve.Infrastructure.Plugins.Cluster;

public sealed record PluginTypeEntry(
    string TypeId, Guid RepositoryId, string InstalledVersion, string? ArtifactSha256, SignatureStatus SignatureStatus)
{
    public string? ManifestJson { get; init; }
}

public sealed class PluginTypeState(FrozenDictionary<string, PluginTypeEntry> types)
{
    public const string AggregateType = "plugin_type";

    public FrozenDictionary<string, PluginTypeEntry> Types => types;

    public static string Fold(string pluginTypeId) => pluginTypeId.Trim().ToLowerInvariant();

    public PluginTypeEntry? Find(string pluginTypeId) => types.GetValueOrDefault(Fold(pluginTypeId));

    public static PluginTypeState Build(IReadOnlyList<PluginInstallation> installations, PluginTypeState? previous = null)
    {
        var entries = installations
            .ToFrozenDictionary(
                installation => Fold(installation.PluginTypeId),
                installation => new PluginTypeEntry(
                    installation.PluginTypeId, installation.RepositoryId, installation.InstalledVersion, installation.ArtifactSha256,
                    installation.SignatureStatus)
                {
                    ManifestJson = installation.ArtifactManifestJson,
                },
                StringComparer.Ordinal);
        return previous is not null && previous.Types.Count == entries.Count
            && entries.All(entry => previous.Types.GetValueOrDefault(entry.Key) == entry.Value)
            ? previous
            : new PluginTypeState(entries);
    }
}
