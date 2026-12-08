using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.Infrastructure.Plugins.Catalogue;

internal sealed record NativePluginEntry(
    string PluginTypeId,
    string? Version,
    string DirectoryPath,
    string AssemblyPath,
    PluginDeclaration Declared,
    PluginManifestPermissions RequestedFallback);

internal sealed record NativePluginRefusal(
    string? PluginTypeId,
    string? Version,
    string DirectoryPath,
    string Code,
    string Problem)
{
    public string? OccurrenceVersion { get; init; } = Version;

    public bool Audited { get; init; }

    public bool RepeatsOnBoot { get; init; } = true;

    public bool UpgradeHostCures { get; init; }

    public static NativePluginRefusal OfEntry(
        string? pluginTypeId, string? version, string directoryPath, Reeve.Application.Versioning.PluginEntry.Refused refusal) =>
        new(pluginTypeId, version, directoryPath, refusal.Reason, refusal.Describe())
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

internal sealed record NativeCatalogueScan(
    IReadOnlyList<NativePluginEntry> Entries,
    IReadOnlyList<NativePluginRefusal> Refusals);
