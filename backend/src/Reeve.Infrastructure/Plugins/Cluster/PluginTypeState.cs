using System.Collections.Frozen;
using Reeve.Domain.Entities;
using SignatureStatus = Reeve.Domain.Entities.SignatureStatus;

namespace Reeve.Infrastructure.Plugins.Cluster;

public sealed record PluginTypeEntry(
    string TypeId, Guid RepositoryId, string InstalledVersion, string? ArtifactSha256, SignatureStatus SignatureStatus);

public sealed class PluginTypeState(FrozenDictionary<string, PluginTypeEntry> types)
{
    public const string AggregateType = "plugin_type";

    public FrozenDictionary<string, PluginTypeEntry> Types => types;

    public static string Fold(string pluginTypeId) => pluginTypeId.Trim().ToLowerInvariant();

    public PluginTypeEntry? Find(string pluginTypeId) => types.GetValueOrDefault(Fold(pluginTypeId));

    public static PluginTypeState Build(IReadOnlyList<PluginInstallation> installations) => new(installations
        .GroupBy(installation => Fold(installation.PluginTypeId))
        .Select(ofType => PluginInstallationPrecedence.Pick(ofType, ofType.Key))
        .OfType<PluginInstallation>()
        .ToFrozenDictionary(
            picked => Fold(picked.PluginTypeId),
            picked => new PluginTypeEntry(
                picked.PluginTypeId, picked.RepositoryId, picked.InstalledVersion, picked.ArtifactSha256, picked.SignatureStatus),
            StringComparer.Ordinal));
}
