using Microsoft.Extensions.Logging;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.PluginAbstractions;
using Reeve.PluginPackaging;
using Reeve.PluginPackaging.Hosts;

namespace Reeve.Infrastructure.Plugins.Wasm;

internal static partial class WasmManifestGate
{
    public static async Task<WasmGateResult> EvaluateAsync(
        InstalledPluginManifest manifest,
        Reeve.Application.Versioning.IHostRuntimeVersion hostRuntime,
        IWasmRuntime runtime,
        bool requireSignature,
        ILogger logger,
        CancellationToken ct,
        IReadOnlyList<SigningKeyCandidate>? signingCandidates = null)
    {
        if (IdentityDecline(manifest, logger) is { } identityDecline)
            return identityDecline;

        var floorJudgement = Reeve.Application.Versioning.PluginEntryResolver.JudgeWasm(manifest.RawManifestJson, hostRuntime);
        if (floorJudgement.Refusal is { } floorRefusal)
        {
            logger.LogWarning(
                "Skipping WASM plugin '{PluginTypeId}' in '{Directory}': {Reason}.",
                manifest.PluginTypeId, manifest.DirectoryPath, floorRefusal.Describe());
            return WasmGateResult.Decline(floorRefusal.Reason, judgesArtifact: true) with { UpgradeHostCures = floorRefusal.UpgradeHostCures };
        }

        if (PreLoadDecline(manifest, logger, out var wasmPath) is { } preLoadDecline)
            return preLoadDecline;

        if (requireSignature && SignatureDecline(manifest, wasmPath, logger, signingCandidates) is { } signatureDecline)
            return signatureDecline;

        var (module, descriptor, loadDecline) = await LoadAsync(runtime, wasmPath, logger, ct);
        if (loadDecline is not null)
            return loadDecline;

        if (!EchoMatchesManifest(manifest, descriptor, logger))
        {
            Release(runtime, module);
            return WasmGateResult.Decline("echo_mismatch", descriptor.Kind, judgesArtifact: true);
        }

        if (ConfigHostFaults(manifest.Permissions.Hosts, descriptor) is { Count: > 0 } hostFaults)
        {
            logger.LogWarning(
                "WASM plugin '{PluginTypeId}': manifest hosts refused: {Faults}",
                manifest.PluginTypeId, string.Join("; ", hostFaults.Select(f => f.Message)));
            Release(runtime, module);
            return WasmGateResult.Decline("invalid_manifest", descriptor.Kind, judgesArtifact: true);
        }

        if (floorJudgement.UnmetFloor is { } warnedFloor)
        {
            logger.LogWarning(
                "WASM plugin '{PluginTypeId}' loads although it asks for SDK >= {Floor} and this host provides {HostSdk} (compatibility is set to warn).",
                manifest.PluginTypeId, warnedFloor, hostRuntime.SdkVersion);
        }

        return WasmGateResult.Pass(descriptor, wasmPath, module) with { UnmetFloor = floorJudgement.UnmetFloor };
    }

    private static WasmGateResult? IdentityDecline(InstalledPluginManifest manifest, ILogger logger)
    {
        if (manifest.LoaderKind != PluginLoaderKind.Wasm)
            return WasmGateResult.Decline("not_a_wasm_manifest", judgesArtifact: true);

        if (PluginReleaseManifest.IsReservedPluginTypeId(manifest.PluginTypeId))
        {
            logger.LogError(
                "WASM registration REFUSED for the install in '{Directory}': pluginTypeId '{PluginTypeId}' is a "
                + "reserved (an api/plugins route segment or the platform's own plugin type id). Nothing from that "
                + "directory is registered; rename the plugin type and re-install it.",
                manifest.DirectoryPath, manifest.PluginTypeId);
            return WasmGateResult.Decline("reserved_plugin_type_id", repeatsOnBoot: true);
        }

        if (Reeve.PluginPackaging.PluginTypeIdRule.ClaimsReservedStorageNamespace(manifest.PluginTypeId))
        {
            logger.LogError(
                "WASM registration REFUSED for the install in '{Directory}': pluginTypeId '{PluginTypeId}' contains ':' "
                + "or is a dot segment, so as an object-storage namespace it would reach a core or foreign namespace. "
                + "Nothing from that directory is registered; rename the plugin type and re-install it.",
                manifest.DirectoryPath, manifest.PluginTypeId);
            return WasmGateResult.Decline("reserved_storage_namespace", repeatsOnBoot: true);
        }

        return null;
    }

    private static WasmGateResult? PreLoadDecline(InstalledPluginManifest manifest, ILogger logger, out string wasmPath)
    {
        wasmPath = "";
        if (string.IsNullOrWhiteSpace(manifest.ModuleAssetName))
        {
            logger.LogWarning(
                "Manifest in '{Directory}' declares loader=wasm but has no moduleAssetName; skipping.",
                manifest.DirectoryPath);
            return WasmGateResult.Decline("missing_module_asset_name", repeatsOnBoot: true);
        }

        if (!Reeve.PluginPackaging.PluginWasmAbi.IsSupportedAbiVersion(manifest.AbiVersion))
        {
            logger.LogWarning(
                "Skipping WASM plugin '{PluginTypeId}' in '{Directory}': abiVersion '{Abi}' is not supported (host ABI {Host}).",
                manifest.PluginTypeId, manifest.DirectoryPath, manifest.AbiVersion, Reeve.PluginPackaging.PluginWasmAbi.CurrentAbiVersion);
            return WasmGateResult.Decline("unsupported_abi_version", judgesArtifact: true);
        }

        wasmPath = Path.Combine(manifest.DirectoryPath, manifest.ModuleAssetName);

        var fullModule = Path.GetFullPath(wasmPath);
        var fullDir = Path.GetFullPath(manifest.DirectoryPath);
        if (!fullModule.StartsWith(fullDir + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !fullModule.StartsWith(fullDir + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
        {
            logger.LogWarning(
                "Skipping WASM plugin '{PluginTypeId}': resolved module path '{Module}' escapes its install directory.",
                manifest.PluginTypeId, wasmPath);
            return WasmGateResult.Decline("module_path_escapes_install_dir", repeatsOnBoot: true);
        }

        if (!File.Exists(wasmPath))
        {
            logger.LogWarning(
                "Manifest in '{Directory}' declares moduleAssetName '{Module}' but the file is missing; skipping.",
                manifest.DirectoryPath, manifest.ModuleAssetName);
            return WasmGateResult.Decline("module_file_missing");
        }

        return null;
    }

    private static WasmGateResult? SignatureDecline(
        InstalledPluginManifest manifest,
        string wasmPath,
        ILogger logger,
        IReadOnlyList<SigningKeyCandidate>? signingCandidates)
    {
        // The keys come from the operator's trust (the repository pin and the trusted, non-revoked keys), never
        // from the manifest on disk: a key the artefact names for itself would let a revoked signer keep loading.
        var sigResult = PluginSignatureVerifier.Verify(
            wasmPath,
            manifest.RawManifestJson ?? "",
            manifest.ManifestSignature,
            manifest.ManifestSignedBy,
            signingCandidates ?? []);

        if (sigResult.Status != SignatureStatus.Verified)
        {
            var reason = sigResult.Reason ?? "signature_invalid";
            logger.LogWarning(
                "Skipping WASM module '{Module}' — signature verification failed ({Reason}). RequireSignatureWasm=true.",
                wasmPath, reason);
            return WasmGateResult.Decline(
                $"signature_{reason}",
                judgesArtifact: PluginSignatureVerifier.JudgesArtifact(reason),
                repeatsOnBoot: SignatureDeclineRepeatsOnBoot(reason));
        }

        LogWasmModuleSignatureVerified(logger, wasmPath);

        return null;
    }

    private static async Task<(IWasmModule Module, WasmPluginDescriptor Descriptor, WasmGateResult? Decline)> LoadAsync(
        IWasmRuntime runtime, string wasmPath, ILogger logger, CancellationToken ct)
    {
        IWasmModule module;
        IWasmModule? loaded = null;
        WasmPluginDescriptor descriptor;
        try
        {
            module = runtime.LoadModule(wasmPath, new WasmModuleOptions());
            loaded = module;
            descriptor = await runtime.DescribeAsync(module, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Release(runtime, loaded);
            throw;
        }
        catch (Exception ex) when (Reeve.PluginPackaging.Loading.PluginReadFailure.Is(ex))
        {
            logger.LogWarning(ex, "Could not read WASM plugin module '{Module}'.", wasmPath);
            Release(runtime, loaded);
            return (null!, null!, WasmGateResult.Decline("module_unreadable"));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to describe WASM plugin module '{Module}'.", wasmPath);
            Release(runtime, loaded);
            return (null!, null!, WasmGateResult.Decline(
                "describe_failed", judgesArtifact: true, repeatsOnBoot: DescribeFailureRepeatsOnBoot(ex)));
        }

        return (module, descriptor, null);
    }

    internal static IReadOnlyList<PluginConfigHostFault> ConfigHostFaults(IEnumerable<string> hosts, WasmPluginDescriptor descriptor) =>
        PluginConfigHostToken.FieldFaults(
            hosts,
            (descriptor.ConfigSchema ?? Array.Empty<PluginConfigField>())
                .Select(field => WasmDescriptorJson.HasUnknownType(field) ? field with { Type = PluginConfigFieldType.Select } : field)
                .ToList());

    internal static async Task<IReadOnlyList<PluginConfigHostFault>> DescribeConfigHostFaultsAsync(
        IWasmRuntime runtime, string modulePath, IReadOnlyCollection<string> hosts, ILogger logger, CancellationToken ct)
    {
        IWasmModule? module = null;
        try
        {
            module = runtime.LoadModule(modulePath, new WasmModuleOptions());
            return ConfigHostFaults(hosts, await runtime.DescribeAsync(module, ct));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex,
                "Install gate: could not describe WASM module '{Module}' for the config fields its host tokens name; the install is refused.",
                modulePath);
            return [new PluginConfigHostFault(
                PluginConfigHostTokenFault.Uninspectable,
                $"the artifact could not be inspected for the fields its host tokens name: {ex.Message}")];
        }
        finally
        {
            Release(runtime, module);
        }
    }

    private static void Release(IWasmRuntime runtime, IWasmModule? module)
    {
        if (module is not null)
        {
            runtime.Evict(module);
        }
    }

    internal static bool SignatureDeclineRepeatsOnBoot(string verifierReason) =>
        verifierReason != PluginSignatureVerifier.ArtifactUnreadable;

    internal static bool DescribeFailureRepeatsOnBoot(Exception exception) =>
        exception is not OperationCanceledException and not ObjectDisposedException;

    public static bool EchoMatchesManifest(
        InstalledPluginManifest manifest, WasmPluginDescriptor descriptor, ILogger logger)
    {
        if (descriptor.RequestedPermissions is { Count: > 0 } echoed)
        {
            var manifestCodes = new HashSet<string>(manifest.Permissions.Codes, StringComparer.Ordinal);
            if (!manifestCodes.SetEquals(echoed))
            {
                logger.LogWarning(
                    "WASM plugin '{PluginTypeId}': describe() requested permissions [{Echoed}] do not match the signed manifest [{Manifest}]; skipping (a module may not request more than its manifest declares).",
                    manifest.PluginTypeId, string.Join(",", echoed), string.Join(",", manifest.Permissions.Codes));
                return false;
            }
        }

        if (descriptor.RequestedDeviceTypes is { Count: > 0 } echoedTypes)
        {
            var manifestTypes = new HashSet<string>(manifest.Permissions.DeviceTypeNames, StringComparer.Ordinal);
            if (!manifestTypes.SetEquals(echoedTypes))
            {
                logger.LogWarning(
                    "WASM plugin '{PluginTypeId}': describe() requested device types [{Echoed}] do not match the signed manifest [{Manifest}]; skipping.",
                    manifest.PluginTypeId, string.Join(",", echoedTypes), string.Join(",", manifest.Permissions.DeviceTypeNames));
                return false;
            }
        }

        if (descriptor.RequestedHosts is { Count: > 0 } echoedHosts)
        {
            var manifestHosts = new HashSet<string>(manifest.Permissions.Hosts, StringComparer.OrdinalIgnoreCase);
            if (!manifestHosts.SetEquals(echoedHosts.Select(h => h.Trim())))
            {
                logger.LogWarning(
                    "WASM plugin '{PluginTypeId}': describe() requested hosts [{Echoed}] do not match the signed manifest [{Manifest}]; skipping.",
                    manifest.PluginTypeId, string.Join(",", echoedHosts), string.Join(",", manifest.Permissions.Hosts));
                return false;
            }
        }

        return true;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "WASM module '{Module}' signature verified.")]
    private static partial void LogWasmModuleSignatureVerified(ILogger logger, string module);
}

internal sealed record WasmGateResult(
    bool Passed,
    WasmPluginDescriptor? Descriptor,
    string? WasmPath,
    IWasmModule? Module,
    WasmPluginKind Kind,
    string? DeclineReason,
    bool JudgesArtifact = false,
    bool RepeatsOnBoot = false)
{
    public Reeve.PluginPackaging.SemVer? UnmetFloor { get; init; }

    public bool UpgradeHostCures { get; init; }

    public static WasmGateResult Pass(WasmPluginDescriptor descriptor, string wasmPath, IWasmModule module) =>
        new(true, descriptor, wasmPath, module, descriptor.Kind, null);

    public static WasmGateResult Decline(
        string reason, WasmPluginKind kind = WasmPluginKind.Unknown, bool judgesArtifact = false, bool? repeatsOnBoot = null) =>
        new(false, null, null, null, kind, reason, judgesArtifact, repeatsOnBoot ?? judgesArtifact);
}
