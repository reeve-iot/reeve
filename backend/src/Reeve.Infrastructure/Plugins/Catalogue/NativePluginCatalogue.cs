using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Reeve.Application.Versioning;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Reeve.PluginPackaging;

namespace Reeve.Infrastructure.Plugins.Catalogue;

internal sealed partial class NativePluginCatalogue(
    InstalledPluginFiles installedPluginFiles,
    ILogger logger,
    IHostRuntimeVersion hostRuntime,
    PluginsOptions options) : IDisposable
{
    private IDisposable? keyChangeSubscription;

    public void Dispose() => keyChangeSubscription?.Dispose();

    public NativePluginCatalogue ForgetStartVerdictsOnKeyChange(ITrustedKeysRevalidationSignal signal)
    {
        keyChangeSubscription = signal.ListenForKeyChanges(ForgetStartVerdicts);
        return this;
    }

    public InstalledPluginManifest? ReadOwning(string assemblyPath) =>
        InstalledPluginManifest.TryReadOwning(assemblyPath, PluginRepositoryService.ResolveLoadRoots(options));

    public NativeCatalogueScan Scan(
        IReadOnlyDictionary<string, string?> installedVersionByTypeId, IReadOnlyDictionary<string, Guid>? installationByTypeId = null)
    {
        var installed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (typeId, version) in installedVersionByTypeId)
            installed[typeId] = version ?? string.Empty;

        var roots = InstalledPluginFiles.ExistingRoots(PluginRepositoryService.ResolveLoadRoots(options));
        if (roots.Count == 0)
            return new NativeCatalogueScan([], []);

        var selection = Select(roots, installed, null, installationByTypeId);
        var signingInfo = new Dictionary<string, InstalledPluginFiles.DllSigningInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots)
            foreach (var entry in installedPluginFiles.LoadSigningInfo(root, selection.EntryResolutions))
                signingInfo.TryAdd(entry.Key, entry.Value);

        var entries = new List<NativePluginEntry>();
        var refusals = new List<NativePluginRefusal>(selection.Refusals);
        foreach (var (manifest, resolved) in selection.Accepted)
        {
            if (!PassesSignature(resolved.EntryPath, manifest, installed, signingInfo, null, out var rejectedVersion, out var rejectedReason))
            {
                refusals.Add(SignatureRefusal(manifest, rejectedReason) with { OccurrenceVersion = rejectedVersion });
                continue;
            }

            switch (Read(manifest))
            {
                case NativeEntryReading.Found found:
                    entries.Add(found.Entry);
                    break;
                case NativeEntryReading.Refused refused:
                    refusals.Add(refused.Refusal);
                    break;
            }
        }

        refusals.AddRange(UnownedAssemblies(roots));
        return new NativeCatalogueScan(entries, refusals);
    }

    public NativeEntryReading Read(InstalledPluginManifest manifest)
    {
        if (manifest.LoaderKind != PluginLoaderKind.Native)
            throw new ArgumentException("Only a native manifest has a catalogue entry.", nameof(manifest));

        if (PluginManifestEra.IsSignedUnderRetiredAlgorithm(manifest.RawManifestJson))
            return new NativeEntryReading.Refused(NativePluginRefusal.OfEntry(
                manifest.PluginTypeId, manifest.Version, manifest.DirectoryPath, new PluginEntry.Refused(PluginEntryRefusal.SignatureRetired)));

        if (manifest.DeclaredProblem is { } problem)
            return Refuse(manifest, Reeve.PluginPackaging.PluginManifestReasons.InvalidDeclaration, problem);

        if (manifest.Declared is not { } declared)
            return Refuse(
                manifest,
                Reeve.PluginPackaging.PluginManifestReasons.DeclarationMissing,
                Reeve.PluginPackaging.PluginManifestReasons.DeclarationMissingProblem(manifest.PluginTypeId, manifest.Version));

        switch (manifest.ResolveEntry(hostRuntime).Entry)
        {
            case PluginEntry.Refused refusal:
                return new NativeEntryReading.Refused(NativePluginRefusal.OfEntry(manifest.PluginTypeId, manifest.Version, manifest.DirectoryPath, refusal));
            case PluginEntry.Resolved resolved:
                if (!File.Exists(resolved.EntryPath))
                    return Refuse(
                        manifest,
                        NativePluginRefusals.EntryDllMissing,
                        NativePluginRefusals.EntryDllMissingProblem(resolved.EntryPath, manifest.PluginTypeId, manifest.Version));
                return new NativeEntryReading.Found(new NativePluginEntry(
                    manifest.PluginTypeId, manifest.Version, manifest.DirectoryPath, resolved.EntryPath, declared, manifest.Permissions));
            default:
                throw new ArgumentException("Only a native manifest has a catalogue entry.", nameof(manifest));
        }
    }

    private readonly ConcurrentDictionary<string, StartVerdict> startVerdicts = new(StringComparer.Ordinal);
    private long startVerifications;
    private long verdictGeneration;

    internal void ForgetStartVerdicts()
    {
        Interlocked.Increment(ref verdictGeneration);
        startVerdicts.Clear();
    }

    internal long StartVerifications => Interlocked.Read(ref startVerifications);

    public NativePluginRefusal? VerifyForRegistration(InstalledPluginManifest manifest, NativePluginEntry entry) =>
        Verify(manifest, entry, checkSignature: true);

    public NativePluginRefusal? VerifyForStart(InstalledPluginManifest manifest, NativePluginEntry entry)
    {
        var file = new FileInfo(entry.AssemblyPath);
        if (!file.Exists)
            return Verify(manifest, entry, options.RequireSignature);

        var key = file.FullName;
        var stamp = new FileStamp(file.Length, file.LastWriteTimeUtc.Ticks);
        var generation = Interlocked.Read(ref verdictGeneration);
        if (startVerdicts.TryGetValue(key, out var known) && known.Stamp == stamp && known.Generation == generation)
            return known.Refusal;

        Interlocked.Increment(ref startVerifications);
        var refusal = Verify(manifest, entry, options.RequireSignature);
        if (refusal is null || refusal.RepeatsOnBoot)
            startVerdicts[key] = new StartVerdict(stamp, generation, refusal);
        else
            startVerdicts.TryRemove(key, out _);
        return refusal;
    }

    private NativePluginRefusal? Verify(InstalledPluginManifest manifest, NativePluginEntry entry, bool checkSignature)
    {
        if (!PluginAssemblyValidator.IsManagedAssembly(entry.AssemblyPath, out var invalidReason))
        {
            var unreadable = invalidReason?.StartsWith("unreadable", StringComparison.Ordinal) == true;
            return new NativePluginRefusal(
                manifest.PluginTypeId, manifest.Version, manifest.DirectoryPath,
                NativePluginRefusals.NotManagedAssembly,
                NativePluginRefusals.NotManagedAssemblyProblem(manifest.PluginTypeId, manifest.Version))
            {
                RepeatsOnBoot = !unreadable,
            };
        }

        if (!checkSignature)
            return null;

        Dictionary<string, string> installed = new(StringComparer.OrdinalIgnoreCase);
        if (options.RequireSignature)
        {
            if (installedPluginFiles.InstalledVersionsOrNull(manifest.PluginTypeId) is not { } records)
            {
                installedPluginFiles.AuditLoadFireAndForget("plugin.signature.rejected", manifest.PluginTypeId,
                    new { pluginTypeId = manifest.PluginTypeId, reason = PluginSignatureVerifier.SigningInfoUnavailable });
                return new NativePluginRefusal(
                    manifest.PluginTypeId, manifest.Version, manifest.DirectoryPath,
                    PluginSignatureVerifier.SigningInfoUnavailable,
                    NativePluginRefusals.SigningInfoUnavailableProblem(manifest.PluginTypeId, manifest.Version))
                {
                    RepeatsOnBoot = false,
                };
            }

            installed = new Dictionary<string, string>(records, StringComparer.OrdinalIgnoreCase);
        }

        var signingInfo = installedPluginFiles.LoadSigningInfo(
            manifest.DirectoryPath,
            new Dictionary<string, PluginEntryResolution>(StringComparer.Ordinal)
            {
                [Path.GetFullPath(manifest.DirectoryPath)] = manifest.ResolveEntry(hostRuntime),
            });
        if (PassesSignature(entry.AssemblyPath, manifest, installed, signingInfo, null, out var rejectedVersion, out var rejectedReason))
            return null;

        return SignatureRefusal(manifest, rejectedReason) with { RepeatsOnBoot = rejectedVersion is not null };
    }

    internal static NativePluginRefusal SignatureRefusal(InstalledPluginManifest manifest, string? reason) =>
        reason == SdkCompatibility.FloorBelowBuildCode
            ? new NativePluginRefusal(
                manifest.PluginTypeId, manifest.Version, manifest.DirectoryPath,
                SdkCompatibility.FloorBelowBuildCode,
                NativePluginRefusals.FloorBelowBuildProblem(manifest.PluginTypeId, manifest.Version))
            : new NativePluginRefusal(
                manifest.PluginTypeId, manifest.Version, manifest.DirectoryPath,
                NativePluginRefusals.SignatureRejected,
                NativePluginRefusals.SignatureRejectedProblem(manifest.PluginTypeId, manifest.Version));

    private static Dictionary<string, List<InstalledPluginManifest>> GroupCandidates(
        IReadOnlyList<string> roots,
        Dictionary<string, IReadOnlyList<InstalledPluginManifest>> manifestsByRoot,
        HashSet<string> manifestDirectories)
    {
        var candidatesByTypeId = new Dictionary<string, List<InstalledPluginManifest>>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots)
        {
            foreach (var m in manifestsByRoot[root])
            {
                manifestDirectories.Add(Path.GetFullPath(m.DirectoryPath));

                if (!candidatesByTypeId.TryGetValue(m.PluginTypeId, out var list))
                {
                    list = new List<InstalledPluginManifest>();
                    candidatesByTypeId[m.PluginTypeId] = list;
                }
                list.Add(m);
            }
        }

        return candidatesByTypeId;
    }

    private void RefuseUnrecorded(
        string pluginTypeId,
        InstalledManifestChoice choice,
        string? refusalRoot,
        NativeBootLedger? ledger,
        List<NativePluginRefusal> refusals)
    {
        var removed = UnrecordedPluginTypes.Remove(pluginTypeId, choice.Unrecorded, refusalRoot!, logger);
        logger.LogWarning(
            "'{PluginTypeId}' has no install record, so its {Count} version director(ies) in the install root are not loaded; "
            + "{Removed} removed. Install the plugin again from its repository to use it.",
            pluginTypeId, choice.Unrecorded.Count, removed);
        ledger?.RecordOccurrence(pluginTypeId, null, "no install record; not loaded");
        refusals.Add(new NativePluginRefusal(
            pluginTypeId, null, choice.Unrecorded[0].DirectoryPath,
            NativePluginRefusals.NoInstallRecord, NativePluginRefusals.NoInstallRecordProblem(pluginTypeId)));
    }

    private void RefuseMissingPin(
        string pluginTypeId,
        string? installedVersion,
        IReadOnlyList<InstalledPluginManifest> candidates,
        string onDisk,
        NativeBootLedger? ledger,
        List<NativePluginRefusal> refusals)
    {
        ledger?.RecordOccurrence(pluginTypeId, null, $"the pinned version {installedVersion} is not on disk");
        logger.LogError(
            "'{PluginTypeId}' is NOT loaded. The install record pins version {Installed}, and this "
            + "node's plugin volume holds only [{OnDisk}]. Loading a different version would run code the "
            + "host never installed, so nothing is loaded for this type. Re-install the pinned version, "
            + "or repair this node's plugin volume.",
            pluginTypeId, installedVersion, onDisk);
        refusals.Add(new NativePluginRefusal(
            pluginTypeId, installedVersion, candidates[0].DirectoryPath,
            NativePluginRefusals.PinnedVersionMissing,
            NativePluginRefusals.PinnedVersionMissingProblem(pluginTypeId, installedVersion!))
        {
            OccurrenceVersion = null,
        });
    }

    private void LogResolvedCandidates(string pluginTypeId, string? installedVersion, InstalledPluginManifest winner, string onDisk)
    {
        if (!string.IsNullOrWhiteSpace(installedVersion))
        {
            if (logger.IsEnabled(LogLevel.Information))
            {
                var loggedWinner = InstalledPluginFiles.DirectoryVersionOf(winner);
                LogResolvedToInstalledVersion(logger, pluginTypeId, loggedWinner, winner.DirectoryPath, onDisk);
            }
        }
        else
        {
            logger.LogWarning(
                "'{PluginTypeId}' resolved to the HIGHEST version {Winner} ('{WinnerDir}') out of "
                + "[{OnDisk}] because its installed version is (none recorded). An adopted or "
                + "manually-dropped install resolves this way; a repository install should not.",
                pluginTypeId, InstalledPluginFiles.DirectoryVersionOf(winner), winner.DirectoryPath, onDisk);
        }
    }

    private void LogDeploymentErrors(InstalledPluginManifest winner)
    {
        if (winner.DeploymentErrors is { Count: > 0 } deploymentErrors)
        {
            logger.LogError(
                "Plugin '{PluginTypeId}' at '{Path}' declares a 'deployment' block that this build REFUSES; it will load with no "
                + "workloads until the plugin is re-published against the current manifest schema. Errors: {Errors}",
                winner.PluginTypeId, winner.DirectoryPath, string.Join(" | ", deploymentErrors));
        }
    }

    private void RefuseEntry(
        InstalledManifestChoice choice,
        InstalledPluginManifest installManifest,
        Dictionary<string, string> installedVersionByTypeId,
        NativeBootLedger? ledger,
        List<NativePluginRefusal> refusals)
    {
        var refusal = (PluginEntry.Refused)choice.Entry!;
        logger.LogWarning(
            "Plugin '{PluginTypeId}' in '{Directory}' is not loaded: {Reason} (this host runs .NET {RuntimeMajor} and provides SDK {HostSdk}).",
            installManifest.PluginTypeId, installManifest.DirectoryPath, refusal.Describe(), hostRuntime.Major, hostRuntime.SdkVersion);
        ledger?.RecordOccurrence(installManifest.PluginTypeId,
            InstalledPluginFiles.PinOf(installedVersionByTypeId, installManifest.PluginTypeId), refusal.Reason);
        installedPluginFiles.AuditLoadFireAndForget("plugin.load.rejected", installManifest.PluginTypeId, new
        {
            pluginTypeId = installManifest.PluginTypeId,
            reason = refusal.Reason,
            requiredRuntimeMajor = refusal.RequiredRuntimeMajor,
            requiredSdkVersion = refusal.RequiredSdkVersion?.ToString(),
        });
        refusals.Add(NativePluginRefusal.OfEntry(
            installManifest.PluginTypeId, installManifest.Version, installManifest.DirectoryPath, refusal) with
        {
            OccurrenceVersion = InstalledPluginFiles.PinOf(installedVersionByTypeId, installManifest.PluginTypeId),
            Audited = true,
        });
    }

    private void RefuseEntryDllMissing(
        InstalledPluginManifest installManifest,
        PluginEntry.Resolved entry,
        NativeBootLedger? ledger,
        List<NativePluginRefusal> refusals)
    {
        logger.LogWarning(
            "Manifest in '{Directory}' declares dllAssetName '{Dll}' but the file is missing; skipping.",
            installManifest.DirectoryPath, installManifest.DllAssetName);
        ledger?.RecordOccurrence(installManifest.PluginTypeId, null, "entry_dll_missing");
        refusals.Add(new NativePluginRefusal(
            installManifest.PluginTypeId, installManifest.Version, installManifest.DirectoryPath,
            NativePluginRefusals.EntryDllMissing,
            NativePluginRefusals.EntryDllMissingProblem(entry.EntryPath, installManifest.PluginTypeId, installManifest.Version))
        {
            OccurrenceVersion = null,
        });
    }

    private void RefuseNotManagedAssembly(
        InstalledManifestChoice choice,
        InstalledPluginManifest installManifest,
        PluginEntry.Resolved entry,
        Dictionary<string, string> installedVersionByTypeId,
        NativeBootLedger? ledger,
        List<NativePluginRefusal> refusals)
    {
        var invalidReason = choice.InvalidReason;
        logger.LogWarning(
            "Entry DLL '{Path}' is not a valid .NET assembly ({Reason}); skipping.",
            entry.EntryPath, invalidReason);
        ledger?.RecordOccurrence(
            installManifest.PluginTypeId,
            invalidReason?.StartsWith("unreadable", StringComparison.Ordinal) == true
                ? null
                : InstalledPluginFiles.PinOf(installedVersionByTypeId, installManifest.PluginTypeId),
            "not_a_managed_assembly");
        refusals.Add(new NativePluginRefusal(
            installManifest.PluginTypeId, installManifest.Version, installManifest.DirectoryPath,
            NativePluginRefusals.NotManagedAssembly,
            NativePluginRefusals.NotManagedAssemblyProblem(installManifest.PluginTypeId, installManifest.Version))
        {
            OccurrenceVersion = invalidReason?.StartsWith("unreadable", StringComparison.Ordinal) == true
                ? null
                : InstalledPluginFiles.PinOf(installedVersionByTypeId, installManifest.PluginTypeId),
        });
    }

    internal NativeSelection Select(
        IReadOnlyList<string> roots,
        Dictionary<string, string> installedVersionByTypeId,
        NativeBootLedger? ledger,
        IReadOnlyDictionary<string, Guid>? installationByTypeId = null)
    {
        var refusals = new List<NativePluginRefusal>();
        var manifestsByRoot = roots.ToDictionary(root => root, root => InstalledPluginManifest.ScanInstallRoot(
            root,
            invalidManifestPath => logger.LogWarning(
                "Ignoring unreadable plugin manifest at '{Path}'; its directory is not loaded.",
                invalidManifestPath)), StringComparer.Ordinal);
        var entryResolutions = new Dictionary<string, PluginEntryResolution>(StringComparer.Ordinal);
        foreach (var manifest in manifestsByRoot.Values.SelectMany(manifests => manifests))
            entryResolutions[Path.GetFullPath(manifest.DirectoryPath)] = manifest.ResolveEntry(hostRuntime);

        var manifestDirectories = new HashSet<string>(StringComparer.Ordinal);
        var candidatesByTypeId = GroupCandidates(roots, manifestsByRoot, manifestDirectories);

        var refusalRoot = UnrecordedPluginTypes.RefusalRoot(options);
        var installManifests = new List<InstalledPluginManifest>();
        var choices = new List<InstalledManifestChoice>();
        foreach (var (pluginTypeId, allCandidates) in candidatesByTypeId)
        {
            installedVersionByTypeId.TryGetValue(pluginTypeId, out var installedVersion);
            var choice = InstalledManifestSelection.Choose(
                allCandidates, installedVersion,
                installationByTypeId is not null && installationByTypeId.TryGetValue(pluginTypeId, out var installationId) ? installationId : null,
                refusalRoot,
                m => entryResolutions[Path.GetFullPath(m.DirectoryPath)]);

            if (choice.Unrecorded.Count > 0)
                RefuseUnrecorded(pluginTypeId, choice, refusalRoot, ledger, refusals);

            if (choice.Outcome == InstalledManifestOutcome.OnlyUnrecorded)
                continue;

            var candidates = choice.Pick.Considered;
            var onDisk = string.Join(", ", candidates.Select(InstalledPluginFiles.DirectoryVersionOf));

            if (choice.Winner is not { } winner)
            {
                RefuseMissingPin(pluginTypeId, installedVersion, candidates, onDisk, ledger, refusals);
                continue;
            }

            if (candidates.Count > 1)
                LogResolvedCandidates(pluginTypeId, installedVersion, winner, onDisk);

            LogDeploymentErrors(winner);

            installManifests.Add(winner);
            choices.Add(choice);
        }

        var assemblyPaths = new List<string>();
        var accepted = new List<(InstalledPluginManifest Manifest, PluginEntry.Resolved Entry)>();
        var resolvedEntriesByManifest = new Dictionary<InstalledPluginManifest, PluginEntry.Resolved>();
        foreach (var choice in choices)
        {
            var installManifest = choice.Winner!;
            switch (choice.Outcome)
            {
                case InstalledManifestOutcome.NotNative:
                    continue;
                case InstalledManifestOutcome.EntryRefused:
                    RefuseEntry(choice, installManifest, installedVersionByTypeId, ledger, refusals);
                    continue;
            }

            var entry = (PluginEntry.Resolved)choice.Entry!;
            resolvedEntriesByManifest[installManifest] = entry;
            installedPluginFiles.WarnWhenFloorUnmet(installManifest.PluginTypeId, entry);
            if (choice.Outcome == InstalledManifestOutcome.EntryDllMissing)
            {
                RefuseEntryDllMissing(installManifest, entry, ledger, refusals);
                continue;
            }
            if (choice.Outcome == InstalledManifestOutcome.NotManagedAssembly)
            {
                RefuseNotManagedAssembly(choice, installManifest, entry, installedVersionByTypeId, ledger, refusals);
                continue;
            }

            assemblyPaths.Add(entry.EntryPath);
            accepted.Add((installManifest, entry));
        }

        return new NativeSelection(
            entryResolutions, installManifests, resolvedEntriesByManifest, assemblyPaths, accepted, manifestDirectories, refusals);
    }

    internal bool PassesSignature(
        string assemblyPath,
        InstalledPluginManifest? owner,
        Dictionary<string, string> installedVersionByTypeId,
        Dictionary<string, InstalledPluginFiles.DllSigningInfo> signingInfoByEntryPath,
        NativeBootLedger? ledger,
        out string? rejectedVersion,
        out string? rejectedReason)
    {
        rejectedVersion = null;
        rejectedReason = null;
        if (installedPluginFiles.VerifyAssemblySignature(
                assemblyPath, signingInfoByEntryPath,
                owner is not null && installedVersionByTypeId.ContainsKey(owner.PluginTypeId) ? owner.PluginTypeId : null,
                out var signatureReason))
            return true;

        rejectedReason = signatureReason;
        rejectedVersion = owner is not null && PluginSignatureVerifier.JudgesArtifact(signatureReason)
            ? InstalledPluginFiles.PinOf(installedVersionByTypeId, owner.PluginTypeId)
            : null;
        ledger?.RecordOccurrence(
            owner?.PluginTypeId ?? Path.GetFileNameWithoutExtension(assemblyPath),
            rejectedVersion,
            signatureReason == SdkCompatibility.FloorBelowBuildCode ? SdkCompatibility.FloorBelowBuildCode : "signature_rejected");
        return false;
    }

    private IEnumerable<NativePluginRefusal> UnownedAssemblies(IReadOnlyList<string> roots)
    {
        var separateInstallRoot = PluginOrphanArtifactBootReporter.ResolveReportableInstallRoot(options);
        var scanned = separateInstallRoot is null || !Directory.Exists(separateInstallRoot)
            ? roots
            : [.. roots, separateInstallRoot];
        var carriers = scanned.SelectMany(CarrierDirectories).ToHashSet(StringComparer.Ordinal);

        var strays = new HashSet<string>(StringComparer.Ordinal);
        foreach (var root in roots)
            foreach (var stray in InstalledPluginManifest.FindConventionAssemblies(root, carriers, separateInstallRoot))
                strays.Add(Path.GetFullPath(stray));
        if (separateInstallRoot is not null && Directory.Exists(separateInstallRoot))
            foreach (var stray in InstalledPluginManifest.FindConventionAssemblies(separateInstallRoot, carriers, null))
                strays.Add(Path.GetFullPath(stray));

        foreach (var stray in strays.Order(StringComparer.Ordinal))
        {
            var fileName = Path.GetFileName(stray);
            logger.LogError(
                "Plugin assembly '{Assembly}' has no {Manifest} beside it; it is not loaded. Pack the plugin with reeve-plugindev.",
                stray, InstalledPluginManifest.FileName);
            installedPluginFiles.AuditLoadFireAndForget("plugin.load.rejected", fileName, new
            {
                reason = NativePluginRefusals.ManifestMissing,
                fileName,
            });
            yield return new NativePluginRefusal(
                null, null, Path.GetDirectoryName(stray)!,
                NativePluginRefusals.ManifestMissing, NativePluginRefusals.ManifestMissingProblem(fileName));
        }
    }

    private static IEnumerable<string> CarrierDirectories(string root)
    {
        var found = Directory.GetFiles(root, InstalledPluginManifest.FileName, SearchOption.AllDirectories)
            .Where(path => !PluginLayerStaging.IsStaging(root, path))
            .ToList();
        return InstalledPluginManifest.WithoutNested(found).Select(path => Path.GetFullPath(Path.GetDirectoryName(path)!));
    }

    private static NativeEntryReading.Refused Refuse(InstalledPluginManifest manifest, string code, string problem) =>
        new NativeEntryReading.Refused(new NativePluginRefusal(
            manifest.PluginTypeId, manifest.Version, manifest.DirectoryPath, code, problem));

    [LoggerMessage(Level = LogLevel.Information, Message = "'{PluginTypeId}' resolved to the INSTALLED version {Winner} ('{WinnerDir}'); other version dirs present and ignored: [{OnDisk}].")]
    private static partial void LogResolvedToInstalledVersion(ILogger logger, string pluginTypeId, string winner, string winnerDir, string onDisk);
}

internal readonly record struct FileStamp(long Length, long LastWriteTicks);

internal sealed record StartVerdict(FileStamp Stamp, long Generation, NativePluginRefusal? Refusal);

internal sealed record NativeSelection(
    IReadOnlyDictionary<string, PluginEntryResolution> EntryResolutions,
    IReadOnlyList<InstalledPluginManifest> Picked,
    IReadOnlyDictionary<InstalledPluginManifest, PluginEntry.Resolved> ResolvedEntries,
    IReadOnlyList<string> AssemblyPaths,
    IReadOnlyList<(InstalledPluginManifest Manifest, PluginEntry.Resolved Entry)> Accepted,
    IReadOnlySet<string> ManifestDirectories,
    IReadOnlyList<NativePluginRefusal> Refusals);
