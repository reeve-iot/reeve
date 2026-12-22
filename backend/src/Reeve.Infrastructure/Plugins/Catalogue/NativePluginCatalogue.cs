using Microsoft.Extensions.Options;
using Reeve.Application.Versioning;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins.Builds;
using Reeve.PluginPackaging;
using SignatureStatus = Reeve.Domain.Entities.SignatureStatus;

namespace Reeve.Infrastructure.Plugins.Catalogue;

internal sealed class NativePluginCatalogue(IHostRuntimeVersion hostRuntime, IOptions<PluginsOptions> options)
{
    public NativeEntryReading Judge(PluginInstallation installation)
    {
        var pluginTypeId = installation.PluginTypeId.Trim();
        var version = installation.InstalledVersion;
        if (PluginReleaseManifest.IsReservedPluginTypeId(pluginTypeId))
            return Reserved(pluginTypeId, version);

        if (string.IsNullOrWhiteSpace(installation.ArtifactManifestJson) || string.IsNullOrWhiteSpace(installation.ArtifactSha256))
            return Refuse(pluginTypeId, version, NativePluginRefusals.NotStored, NativePluginRefusals.NotStoredProblem(pluginTypeId, version));

        if (PluginManifestEra.IsSignedUnderRetiredAlgorithm(installation.ArtifactManifestJson))
            return SignatureRetired(pluginTypeId, version);

        if (options.Value.RequireSignature && installation.SignatureStatus != SignatureStatus.Verified)
            return Refuse(pluginTypeId, version, NativePluginRefusals.SignatureRejected, NativePluginRefusals.SignatureRejectedProblem(pluginTypeId, version));

        var manifest = InstalledPluginManifest.TryParse(installation.ArtifactManifestJson);
        if (manifest is null || !string.Equals(manifest.PluginTypeId, pluginTypeId, StringComparison.OrdinalIgnoreCase))
            return Refuse(pluginTypeId, version, NativePluginRefusals.ManifestUnreadable, NativePluginRefusals.ManifestUnreadableProblem(pluginTypeId, version));

        return Read(
            manifest, pluginTypeId, version,
            PluginEntryResolver.ResolveManifest(manifest.RawManifestJson, hostRuntime).Entry,
            _ => PluginBuildRef.OfManifest(
                pluginTypeId, installation.ArtifactSha256, installation.RepositoryId, version, manifest.RawManifestJson, hostRuntime));
    }

    public NativeEntryReading JudgeDevelopment(InstalledPluginManifest manifest)
    {
        if (PluginReleaseManifest.IsReservedPluginTypeId(manifest.PluginTypeId))
            return Reserved(manifest.PluginTypeId, manifest.Version);

        if (PluginManifestEra.IsSignedUnderRetiredAlgorithm(manifest.RawManifestJson))
            return SignatureRetired(manifest.PluginTypeId, manifest.Version);

        return Read(
            manifest, manifest.PluginTypeId, manifest.Version, manifest.ResolveEntry(hostRuntime).Entry,
            entryPath => new PluginBuildRef.InDirectory(Path.GetFullPath(entryPath)));
    }

    private static NativeEntryReading Read(
        InstalledPluginManifest manifest, string pluginTypeId, string? version, PluginEntry resolution, Func<string, PluginBuildRef?> build)
    {
        if (manifest.DeclaredProblem is { } problem)
            return Refuse(pluginTypeId, version, PluginManifestReasons.InvalidDeclaration, problem);

        if (manifest.Declared is not { } declared)
            return Refuse(
                pluginTypeId, version, PluginManifestReasons.DeclarationMissing,
                PluginManifestReasons.DeclarationMissingProblem(pluginTypeId, version));

        if (resolution is not PluginEntry.Resolved entry)
            return new NativeEntryReading.Refused(NativePluginRefusal.OfEntry(pluginTypeId, version, (PluginEntry.Refused)resolution));

        if (build(entry.EntryPath) is not { } reference)
            return Refuse(pluginTypeId, version, NativePluginRefusals.ManifestUnreadable, NativePluginRefusals.ManifestUnreadableProblem(pluginTypeId, version));

        return new NativeEntryReading.Found(new NativePluginEntry(pluginTypeId, version, reference, declared,
            PluginRequestedPermissionsResolver.WithoutInstallation(reference, manifest.Permissions))
        {
            UnmetFloor = entry.UnmetFloor,
            DeploymentErrors = manifest.DeploymentErrors ?? [],
        });
    }

    private static NativeEntryReading.Refused Reserved(string pluginTypeId, string? version) =>
        Refuse(pluginTypeId, version, NativePluginRefusals.ReservedTypeId, NativePluginRefusals.ReservedTypeIdProblem(pluginTypeId));

    private static NativeEntryReading.Refused SignatureRetired(string pluginTypeId, string? version) =>
        new(NativePluginRefusal.OfEntry(pluginTypeId, version, new PluginEntry.Refused(PluginEntryRefusal.SignatureRetired)));

    private static NativeEntryReading.Refused Refuse(string pluginTypeId, string? version, string code, string problem) =>
        new(new NativePluginRefusal(pluginTypeId, version, code, problem));
}
