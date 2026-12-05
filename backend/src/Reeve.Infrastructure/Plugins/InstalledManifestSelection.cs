using Reeve.Application.Versioning;
using Reeve.Infrastructure.Plugins.Catalogue;

namespace Reeve.Infrastructure.Plugins;

internal enum InstalledManifestOutcome
{
    Chosen,
    NoInstalledVersion,
    OnlyUnrecorded,
    PinnedVersionMissing,
    NotNative,
    EntryRefused,
    EntryDllMissing,
    NotManagedAssembly,
}

internal sealed record InstalledManifestPick(
    IReadOnlyList<InstalledPluginManifest> Unrecorded,
    IReadOnlyList<InstalledPluginManifest> Considered,
    InstalledPluginManifest? Winner);

internal sealed record InstalledManifestChoice(
    InstalledManifestOutcome Outcome,
    InstalledManifestPick Pick,
    PluginEntry? Entry,
    string? InvalidReason)
{
    public InstalledPluginManifest? Winner => Pick.Winner;

    public IReadOnlyList<InstalledPluginManifest> Unrecorded => Pick.Unrecorded;

    public string? Code => Outcome switch
    {
        InstalledManifestOutcome.NoInstalledVersion => NativePluginRefusals.AssemblyMissing,
        InstalledManifestOutcome.OnlyUnrecorded => NativePluginRefusals.NoInstallRecord,
        InstalledManifestOutcome.PinnedVersionMissing => NativePluginRefusals.PinnedVersionMissing,
        InstalledManifestOutcome.EntryRefused => ((PluginEntry.Refused)Entry!).Reason,
        InstalledManifestOutcome.EntryDllMissing => NativePluginRefusals.EntryDllMissing,
        InstalledManifestOutcome.NotManagedAssembly => NativePluginRefusals.NotManagedAssembly,
        _ => null,
    };
}

internal static class InstalledManifestSelection
{
    internal static InstalledManifestPick Pick(
        IReadOnlyList<InstalledPluginManifest> candidates, string? pinnedVersion, Guid? installationId, string? refusalRoot)
    {
        var unrecorded = refusalRoot is not null && string.IsNullOrWhiteSpace(pinnedVersion)
            ? candidates.Where(c => UnrecordedPluginTypes.IsUnder(refusalRoot, c)).ToList()
            : [];
        var considered = unrecorded.Count == 0 ? candidates : candidates.Except(unrecorded).ToList();
        return new InstalledManifestPick(
            unrecorded, considered, InstalledPluginFiles.PickInstalledManifest(considered, pinnedVersion, installationId));
    }

    internal static InstalledManifestChoice Choose(
        IReadOnlyList<InstalledPluginManifest> candidates,
        string? pinnedVersion,
        Guid? installationId,
        string? refusalRoot,
        Func<InstalledPluginManifest, PluginEntryResolution> resolveEntry)
    {
        var pick = Pick(candidates, pinnedVersion, installationId, refusalRoot);
        if (pick.Considered.Count == 0)
        {
            var outcome = pick.Unrecorded.Count > 0
                ? InstalledManifestOutcome.OnlyUnrecorded
                : string.IsNullOrWhiteSpace(pinnedVersion)
                    ? InstalledManifestOutcome.NoInstalledVersion
                    : InstalledManifestOutcome.PinnedVersionMissing;
            return new InstalledManifestChoice(outcome, pick, null, null);
        }

        if (pick.Winner is not { } winner)
            return new InstalledManifestChoice(InstalledManifestOutcome.PinnedVersionMissing, pick, null, null);

        var entry = resolveEntry(winner).Entry;
        switch (entry)
        {
            case PluginEntry.NotNative:
                return new InstalledManifestChoice(InstalledManifestOutcome.NotNative, pick, entry, null);
            case PluginEntry.Refused:
                return new InstalledManifestChoice(InstalledManifestOutcome.EntryRefused, pick, entry, null);
            case PluginEntry.Resolved resolved:
                if (!File.Exists(resolved.EntryPath))
                    return new InstalledManifestChoice(InstalledManifestOutcome.EntryDllMissing, pick, entry, null);
                if (!PluginAssemblyValidator.IsManagedAssembly(resolved.EntryPath, out var invalidReason))
                    return new InstalledManifestChoice(InstalledManifestOutcome.NotManagedAssembly, pick, entry, invalidReason);
                return new InstalledManifestChoice(InstalledManifestOutcome.Chosen, pick, entry, null);
            default:
                throw new ArgumentOutOfRangeException(nameof(resolveEntry));
        }
    }
}
