using Reeve.Infrastructure.Plugins.Builds;
using Reeve.PluginAbstractions;
using Reeve.PluginPackaging;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.Infrastructure.Plugins.Catalogue;

internal sealed record NativePluginEntry(
    string PluginTypeId,
    string? Version,
    PluginBuildRef Build,
    PluginDeclaration Declared,
    PluginManifestPermissions RequestedFallback)
{
    public SemVer? UnmetFloor { get; init; }

    public IReadOnlyList<string> DeploymentErrors { get; init; } = [];
}

internal sealed record NativePluginRefusal(
    string PluginTypeId,
    string? Version,
    string Code,
    string Problem)
{
    public bool UpgradeHostCures { get; init; }

    public static NativePluginRefusal OfEntry(
        string pluginTypeId, string? version, Reeve.Application.Versioning.PluginEntry.Refused refusal) =>
        new(pluginTypeId, version, refusal.Reason, refusal.Describe())
        {
            UpgradeHostCures = refusal.UpgradeHostCures,
        };
}

internal abstract record NativeEntryReading
{
    private NativeEntryReading() { }

    public sealed record Found(NativePluginEntry Entry) : NativeEntryReading;

    public sealed record Refused(NativePluginRefusal Refusal) : NativeEntryReading;
}
