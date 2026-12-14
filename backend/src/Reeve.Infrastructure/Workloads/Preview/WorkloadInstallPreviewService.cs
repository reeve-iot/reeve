using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Common;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Plugins.Workloads;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;
using Reeve.Workloads.Abstractions.Domain.Network;
using Reeve.Workloads.Abstractions.Network;
using Reeve.Workloads.Abstractions.Preview;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Core;
using Reeve.Workloads.Core.Preview;
using Reeve.Workloads.Manifest;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Manual;

using Reeve.Workloads.Domain;
using Reeve.Workloads.Domain.DesiredSpec;
using Reeve.Workloads.Domain.Network;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.PluginDeployment;
namespace Reeve.Infrastructure.Workloads.Preview;

public sealed partial class WorkloadInstallPreviewService : IWorkloadInstallPreviewService
{
    private const string ProspectiveGatewayUrl = "wss://gateway.invalid/hubs/workloads";

    private const string PreviewInstallationLabel = "preview";

    private static readonly WorkloadProviderId ProviderIndependentResolutionArm = Reeve.Workloads.Providers.Docker.DockerProvider.Id;

    private readonly IWorkloadReleaseManifestSource _releaseSource;
    private readonly IWorkloadOrchestratorSettingsService _settingsService;
    private readonly IWorkloadProviderRegistry _providerRegistry;
    private readonly IWorkloadResourceNamerRegistry _namers;
    private readonly INetworkAttachmentEnumerationService _attachmentEnumeration;
    private readonly INetworkAttachmentEvaluator _attachmentEvaluator;
    private readonly string _trustedCaCertificates;
    private readonly IWorkloadGatewaySettingsReader _gatewaySettings;
    private readonly GatewayBaseUrlBuilder _gatewayBaseUrls;
    private readonly ILogger<WorkloadInstallPreviewService> _logger;
    private readonly ProductImageOptions _productImages;

    public WorkloadInstallPreviewService(
        IWorkloadReleaseManifestSource releaseSource,
        IWorkloadOrchestratorSettingsService settingsService,
        IWorkloadProviderRegistry providerRegistry,
        IWorkloadResourceNamerRegistry namers,
        INetworkAttachmentEnumerationService attachmentEnumeration,
        INetworkAttachmentEvaluator attachmentEvaluator,
        IOptions<Reeve.Infrastructure.Configuration.TlsOptions> trustedCaOptions,
        IWorkloadGatewaySettingsReader gatewaySettings,
        GatewayBaseUrlBuilder gatewayBaseUrls,
        ILogger<WorkloadInstallPreviewService> logger,
        IOptions<ProductImageOptions>? productImages = null)
    {
        _productImages = productImages?.Value ?? new ProductImageOptions();
        _releaseSource = releaseSource ?? throw new ArgumentNullException(nameof(releaseSource));
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _providerRegistry = providerRegistry ?? throw new ArgumentNullException(nameof(providerRegistry));
        _namers = namers ?? throw new ArgumentNullException(nameof(namers));
        _attachmentEnumeration = attachmentEnumeration ?? throw new ArgumentNullException(nameof(attachmentEnumeration));
        _attachmentEvaluator = attachmentEvaluator ?? throw new ArgumentNullException(nameof(attachmentEvaluator));
        ArgumentNullException.ThrowIfNull(trustedCaOptions);
        _trustedCaCertificates = Reeve.Infrastructure.Configuration.TlsOptions.Normalize(trustedCaOptions.Value.TrustedCaCertificates);
        _gatewaySettings = gatewaySettings ?? throw new ArgumentNullException(nameof(gatewaySettings));
        _gatewayBaseUrls = gatewayBaseUrls ?? throw new ArgumentNullException(nameof(gatewayBaseUrls));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<WorkloadConsentPreviewResponse> GetConsentPreviewAsync(
        Guid repositoryId,
        string version,
        IReadOnlyDictionary<string, string?>? parameters,
        WorkloadProviderId? provider = null,
        CancellationToken cancellationToken = default)
    {
        ResolvedPreview resolved;
        try
        {
            resolved = await ResolveAsync(repositoryId, version, provider, parameters, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Consent preview for {RepositoryId}@{Version} failed to resolve — blocking.", repositoryId, LogValue.Safe(version));
            return WorkloadConsentPreviewResponse.Blocked(
                $"The deployment could not be previewed: {ex.Message}", repositoryId, version);
        }

        return ToConsentResponse(resolved, repositoryId, version, provider);
    }

    public async Task<WorkloadConsentPreviewResponse> GetDeploymentConsentPreviewAsync(
        DeploymentManifest deployment,
        string moduleId,
        string version,
        IReadOnlyDictionary<string, string?>? parameters,
        WorkloadProviderId? provider = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(deployment);
        ArgumentException.ThrowIfNullOrWhiteSpace(moduleId);
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        ResolvedPreview resolved;
        try
        {
            resolved = await ResolveDeploymentAsync(
                    deployment, moduleId, version, artifactRegistryHost: null, provider, parameters, _productImages, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Consent preview for {ModuleId}@{Version} failed to resolve — blocking.", LogValue.Safe(moduleId), LogValue.Safe(version));
            return WorkloadConsentPreviewResponse.Blocked(
                $"The deployment could not be previewed: {ex.Message}", Guid.Empty, version);
        }

        return ToConsentResponse(resolved, Guid.Empty, version, provider);
    }

    private WorkloadConsentPreviewResponse ToConsentResponse(
        ResolvedPreview resolved, Guid repositoryId, string version, WorkloadProviderId? provider)
    {
        if (!resolved.Ok)
        {
            return WorkloadConsentPreviewResponse.Blocked(resolved.Error!, repositoryId, version);
        }

        var projections = new List<WorkloadConsentProjection>();
        foreach (var wl in resolved.Workloads)
        {
            projections.Add(ProjectConsent(wl, resolved.PluginArtifactRegistryHost, provider));
        }

        return new WorkloadConsentPreviewResponse
        {
            Ok = true,
            RepositoryId = repositoryId,
            Version = version,
            ModuleId = resolved.ModuleId,
            Provider = provider,
            RequiresApprove = projections.Any(p => p.RequiresApprove),
            Workloads = projections,
        };
    }

    private WorkloadConsentProjection ProjectConsent(
        ResolvedWorkload wl,
        string? pluginArtifactRegistryHost,
        WorkloadProviderId? provider)
    {
        var manifest = wl.Manifest;
        var profile = wl.Profile;

        var (imageRef, imageDigest) = ProjectedImage(wl);
        var registryHost = RegistryHostOf(imageRef);
        var crossRegistry = IsCrossRegistry(registryHost, pluginArtifactRegistryHost);

        var privileges = BuildPrivilegeItems(manifest, profile, wl.ResolvedParameters);
        var volumes = manifest.Volumes.Select(ToVolumeItem).ToList();

        var requiresApprove = WorkloadConsentGate.RequiresApproval(
            manifest, wl.ResolvedParameters);

        var authorMdnsJustification = (manifest.Network?.Mdns ?? false)
            ? manifest.HostRequirements.FirstOrDefault(h => h.Kind == HostRequirementKind.Multicast)?.Description
            : null;

        return new WorkloadConsentProjection
        {
            WorkloadId = manifest.Id,
            ImageRef = imageRef,
            ImageDigest = imageDigest,
            RegistryHost = registryHost,
            CrossRegistry = crossRegistry,
            Privileges = privileges,
            Volumes = volumes,
            AuthorDisplayName = manifest.DisplayName,
            AuthorDescription = manifest.Description ?? manifest.Privileges?.NodeLocalState?.Description,
            AuthorMdnsJustification = authorMdnsJustification,
            UnsupportedPodPatch = manifest.UnsupportedPodPatch?.RawJson,
            DangerousPointers = WorkloadPatchDangerousPointers.Annotate(manifest.UnsupportedPodPatch?.RawJson),
            RequiresApprove = requiresApprove,
            ReservedParameters = Reeve.Workloads.Core.Network.ReservedParameterDescriptorProjector.Project(
                manifest, provider is { } requested ? _providerRegistry.Describe(requested) : null),
        };
    }

    private static (string Ref, string? Digest) ProjectedImage(ResolvedWorkload wl)
    {
        var image = wl.Manifest.Image;
        if (string.IsNullOrEmpty(image.Component) || wl.Spec is null)
        {
            return (image.Ref, string.IsNullOrWhiteSpace(image.Digest) ? null : image.Digest);
        }

        var at = wl.Spec.Image.IndexOf('@', StringComparison.Ordinal);
        return at < 0 ? (wl.Spec.Image, null) : (wl.Spec.Image[..at], wl.Spec.Image[(at + 1)..]);
    }

    private static IReadOnlyList<ConsentPrivilegeItem> BuildPrivilegeItems(
        WorkloadManifest manifest,
        WorkloadPrivilegeRequirements profile,
        IReadOnlyDictionary<string, string?> resolvedParameters)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return ConsentPrivilegeCatalog.Project(profile, resolvedParameters);
    }

    private static ConsentVolumeItem ToVolumeItem(WorkloadVolume volume) => new()
    {
        Name = volume.Id,
        Size = volume.Size,
        Criticality = CriticalityToken(volume.Criticality),
        CriticalityDescription = CriticalityDescription(volume.Criticality),
    };

    public async Task<WorkloadPreflightPreviewResponse> GetPreflightAsync(
        Guid repositoryId,
        string version,
        WorkloadProviderId provider,
        IReadOnlyDictionary<string, string?>? parameters,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var settings = await _settingsService.GetAsync(cancellationToken).ConfigureAwait(false);
            if (settings.EffectiveProvider != provider)
            {
                if (_logger.IsEnabled(LogLevel.Information))
                {
                    var safeVersion = LogValue.Safe(version);
                    LogPreviewProviderPinned(_logger, settings.EffectiveProvider, provider, repositoryId, safeVersion);
                }
                provider = settings.EffectiveProvider;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex,
                "Could not resolve the effective provider to pin the preflight preview for {RepositoryId}@{Version} — using the requested provider {Requested} (advisory only).",
                repositoryId, LogValue.Safe(version), provider);
        }

        ResolvedPreview resolved;
        try
        {
            resolved = await ResolveAsync(repositoryId, version, provider, parameters, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Preflight preview for {RepositoryId}@{Version} failed to resolve — blocking.", repositoryId, LogValue.Safe(version));
            return WorkloadPreflightPreviewResponse.Blocked(provider, $"The deployment could not be previewed: {ex.Message}");
        }

        if (!resolved.Ok)
        {
            return WorkloadPreflightPreviewResponse.Blocked(provider, resolved.Error!);
        }

        var runtime = _providerRegistry.TryResolve(provider);
        if (runtime is null)
        {
            return WorkloadPreflightPreviewResponse.Blocked(provider,
                $"No runtime provider for '{provider}' is available in this build — preflight cannot run. " +
                "Pick a compiled-in provider on the Provider step.");
        }

        WorkloadNetworkAttachmentListResponse? attachmentEnumeration = null;
        GatewaySettingsRow? gatewayRow = null;

        var projections = new List<WorkloadPreflightProjection>();
        foreach (var wl in resolved.Workloads)
        {
            cancellationToken.ThrowIfCancellationRequested();

            WorkloadPreflightResult result;
            try
            {
                result = await runtime.PreflightAsync(wl.Spec!, cancellationToken).ConfigureAwait(false);
                if (provider == ManualProvider.Id || provider == DockerProvider.Id)
                {
                    gatewayRow ??= await _gatewaySettings.ReadAsync(cancellationToken).ConfigureAwait(false);
                    result = WithGatewayChecks(result, provider, wl.Spec!, gatewayRow);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex,
                    "Preflight for workload {WorkloadId} of {RepositoryId}@{Version} on provider {Provider} threw — blocking.",
                    wl.Manifest.Id, repositoryId, LogValue.Safe(version), provider);
                return WorkloadPreflightPreviewResponse.Blocked(provider,
                    $"Preflight for '{wl.Manifest.Id}' could not run: {ex.Message}");
            }

            var networkChecks = await MirrorNetworkAttachmentChecksAsync(
                wl, provider, () => attachmentEnumeration, e => attachmentEnumeration = e, cancellationToken)
                .ConfigureAwait(false);

            var checks = result.Checks.Concat(networkChecks).ToList();

            projections.Add(new WorkloadPreflightProjection
            {
                WorkloadId = wl.Manifest.Id,
                Checks = checks.Select(ToCheckDto).ToList(),
                AllPassed = checks.All(c => c.Passed),
                HasBlockingError = checks.Any(c => !c.Passed && c.Severity == PreflightSeverity.Error),
            });
        }

        return new WorkloadPreflightPreviewResponse
        {
            Ok = true,
            Provider = provider,
            Workloads = projections,
            AllPassed = projections.All(p => p.AllPassed),
            HasBlockingError = projections.Any(p => p.HasBlockingError),
        };
    }

    private async Task<IReadOnlyList<PreflightCheck>> MirrorNetworkAttachmentChecksAsync(
        ResolvedWorkload wl,
        WorkloadProviderId provider,
        Func<WorkloadNetworkAttachmentListResponse?> readEnumeration,
        Action<WorkloadNetworkAttachmentListResponse> writeEnumeration,
        CancellationToken cancellationToken)
    {
        if (wl.Profile.NetworkMode != WorkloadNetworkMode.OperatorNetwork)
        {
            return [];
        }

        var names = WorkloadNetworkAttachmentGrammar.SplitNames(
            wl.ResolvedParameters.GetValueOrDefault(
                WorkloadNetworkAttachmentGrammar.NetworkAttachmentsParameter));

        var enumeration = readEnumeration();
        if (enumeration is null)
        {
            try
            {
                enumeration = await _attachmentEnumeration.ListAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex,
                    "The attachment enumeration threw while mirroring the advisory network checks for workload "
                    + "{WorkloadId} — surfacing the provider-unavailable reason.", wl.Manifest.Id);
                enumeration = new WorkloadNetworkAttachmentListResponse
                {
                    Provider = provider,
                    Items = [],
                    UnavailableReason = WorkloadNetworkAttachmentUnavailableReasons.ProviderUnavailable,
                };
            }

            writeEnumeration(enumeration);
        }

        var byName = enumeration.Items
            .GroupBy(i => i.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        NetworkAttachmentEvaluation evaluation;
        try
        {
            evaluation = await _attachmentEvaluator.EvaluateAsync(
                new NetworkAttachmentEvaluationRequest
                {
                    Provider = enumeration.Provider,
                    Mode = wl.Profile.NetworkMode,
                    Kind = wl.Manifest.Kind,
                    Attachments = names.Select(n => ToObservation(n, byName)).ToList(),
                    EnumerationUnavailableReason = enumeration.UnavailableReason,
                    NodeEligibilitySelector = wl.Spec is { NodeSelector.Count: > 0 } spec ? spec.NodeSelector : null,
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex,
                "The network-attachment evaluator threw while mirroring the advisory checks for workload "
                + "{WorkloadId} — the advisory lines are omitted; the install gate is unaffected.",
                wl.Manifest.Id);
            return [];
        }

        return evaluation.Checks;
    }

    internal static NetworkAttachmentObservation ToObservation(
        string name, IReadOnlyDictionary<string, WorkloadNetworkAttachmentDto> byName)
        => new() { Name = name, Exists = byName.ContainsKey(name) };

    private WorkloadPreflightResult WithGatewayChecks(
        WorkloadPreflightResult result, WorkloadProviderId provider, WorkloadDesiredSpec spec, GatewaySettingsRow row)
    {
        if (provider == ManualProvider.Id)
        {
            return result with { Checks = [.. ManualGatewayPreflightChecks.For(row.ManualExternalGatewayUrl), .. result.Checks] };
        }

        var gateway = DockerGatewayPreflightChecks.For(
            _gatewayBaseUrls.BaseUrlFor(provider, row), spec.Network?.HostNetwork == true);
        return result with { Checks = [.. result.Checks, .. gateway] };
    }

    private static WorkloadPreflightCheckDto ToCheckDto(PreflightCheck check) => new()
    {
        Id = check.Id,
        Severity = check.Severity switch
        {
            PreflightSeverity.Info => "info",
            PreflightSeverity.Warning => "warning",
            PreflightSeverity.Error => "error",
            _ => check.Severity.ToString().ToLowerInvariant(),
        },
        Passed = check.Passed,
        Message = check.Message,
        FixSnippet = check.FixSnippet,
    };

    private async Task<ResolvedPreview> ResolveAsync(
        Guid repositoryId,
        string version,
        WorkloadProviderId? provider,
        IReadOnlyDictionary<string, string?>? parameters,
        CancellationToken cancellationToken)
    {
        var release = await _releaseSource.TryGetAsync(repositoryId, version, cancellationToken).ConfigureAwait(false);
        if (release is null)
        {
            return ResolvedPreview.NotOk($"Release '{version}' was not found for this repository.");
        }

        DeploymentManifest? deployment;
        string? pluginTypeId;
        using (var doc = JsonDocument.Parse(release.ManifestJson))
        {
            var root = doc.RootElement;
            pluginTypeId = root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("pluginTypeId", out var typeEl) && typeEl.ValueKind == JsonValueKind.String
                ? typeEl.GetString()
                : null;

            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("deployment", out var deploymentEl))
            {
                return ResolvedPreview.NotOk("This release declares no managed workloads — there is nothing to consent to.");
            }

            deployment = DeploymentManifestParser.Parse(deploymentEl, Reeve.PluginDeployment.ReeveManifestExtensionValidator.Registered, out var errors);
            if (errors.Count > 0)
            {
                return ResolvedPreview.NotOk(
                    $"This release's deployment section is invalid: {string.Join("; ", errors.Select(e => e.ToString()))}");
            }
        }

        if (deployment is null || deployment.Workloads.Count == 0)
        {
            return ResolvedPreview.NotOk("This release declares no managed workloads — there is nothing to consent to.");
        }

        if (Reeve.Infrastructure.Plugins.WorkloadDeploymentConsent.DeclaresComponentImage(deployment))
        {
            return ResolvedPreview.NotOk(
                Reeve.Infrastructure.Plugins.PluginRepositoryService.ComponentImageRefusal);
        }

        return await ResolveDeploymentAsync(
                deployment, pluginTypeId, version, release.PluginArtifactRegistryHost, provider, parameters,
                new ProductImageOptions(), cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<ResolvedPreview> ResolveDeploymentAsync(
        DeploymentManifest deployment,
        string? pluginTypeId,
        string version,
        string? artifactRegistryHost,
        WorkloadProviderId? provider,
        IReadOnlyDictionary<string, string?>? parameters,
        ProductImageOptions productImages,
        CancellationToken cancellationToken)
    {
        var settingsResponse = await _settingsService.GetAsync(cancellationToken).ConfigureAwait(false);
        var settings = settingsResponse.Settings;
        var installationId = PreviewInstallationLabel;
        var operatorValues = parameters ?? new Dictionary<string, string?>(StringComparer.Ordinal);

        var syntheticInstanceId = Guid.NewGuid();
        var bootstrap = new WorkloadBootstrapContext
        {
            InstanceId = syntheticInstanceId,
            SecretName = "",
            Values = ReeveBootstrapValueProvider.WithLibraryKeys(
                ReeveBootstrapValueProvider.Resolve(new ReeveBootstrapInputs
                {
                    InstanceId = syntheticInstanceId,
                    GatewayBaseUrl = ProspectiveGatewayUrl,
                    BackendBaseUrl = ProspectiveGatewayUrl,
                    TrustedCaCertificates = _trustedCaCertificates,
                }),
                syntheticInstanceId),
            AppVersion = version,
        };

        var consentProvider = _providerRegistry.Describe(settingsResponse.EffectiveProvider);
        var resolvedWorkloads = new List<ResolvedWorkload>();
        foreach (var workload in deployment.Workloads)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var resolvedParameters = WorkloadParameterResolver.Resolve(
                workload, operatorValues, _providerRegistry.Describe(provider ?? ProviderIndependentResolutionArm));

            if (provider is null)
            {
                resolvedParameters = resolvedParameters
                    .Where(kvp => !Reeve.Workloads.Core.Network.ReservedParameterDescriptorProjector.IsProviderConditional(kvp.Key))
                    .ToDictionary(kvp => kvp.Key, kvp => kvp.Value, StringComparer.Ordinal);
            }

            var resolvedForProfile = resolvedParameters
                .Where(kvp => kvp.Value is not null)
                .ToDictionary(kvp => kvp.Key, kvp => kvp.Value!, StringComparer.Ordinal);
            var profile = WorkloadPrivilegeRequirements.FromWorkload(workload, resolvedForProfile, consentProvider);

            var spec = provider is { } chosenProvider
                ? WorkloadDesiredSpecFactory.Compute(
                    workload,
                    settings,
                    resolvedParameters,
                    bootstrap with { HostEnv = ReeveHostEnv.Contribute(workload) },
                    _providerRegistry.Describe(chosenProvider),
                    _namers.For(chosenProvider),
                    pluginInstanceId: Guid.Empty,
                    pluginTypeId: pluginTypeId ?? "preview",
                    instanceId: syntheticInstanceId,
                    installationId: installationId,
                    productImages: productImages)
                : null;

            resolvedWorkloads.Add(new ResolvedWorkload(workload, profile, resolvedParameters, spec));
        }

        return ResolvedPreview.OkResult(pluginTypeId, artifactRegistryHost, resolvedWorkloads);
    }

    private static string CriticalityToken(VolumeCriticality criticality) => criticality switch
    {
        VolumeCriticality.Cache => "cache",
        VolumeCriticality.Recoverable => "recoverable",
        VolumeCriticality.Critical => "critical",
        _ => criticality.ToString().ToLowerInvariant(),
    };

    private static string CriticalityDescription(VolumeCriticality criticality) => criticality switch
    {
        VolumeCriticality.Cache => "Cache — reconstructable on loss; never retained on uninstall.",
        VolumeCriticality.Recoverable => "Recoverable — losing it costs work but not identity; offered for restore on reinstall.",
        VolumeCriticality.Critical => $"Critical — losing it orphans bonded devices/networks; retained indefinitely (add the {WorkloadResourceLabels.CriticalityLabelKey}=critical label selector to your backup tool).",
        _ => "Persistent storage.",
    };

    private static string RegistryHostOf(string imageRef)
    {
        if (string.IsNullOrWhiteSpace(imageRef))
        {
            return RegistryMirrorRewriter.DefaultRegistry;
        }

        var slash = imageRef.IndexOf('/');
        if (slash < 0)
        {
            return RegistryMirrorRewriter.DefaultRegistry;
        }

        var firstSegment = imageRef[..slash];
        var isRegistryHost = firstSegment.Contains('.', StringComparison.Ordinal)
            || firstSegment.Contains(':', StringComparison.Ordinal)
            || string.Equals(firstSegment, "localhost", StringComparison.Ordinal);

        if (!isRegistryHost)
        {
            return RegistryMirrorRewriter.DefaultRegistry;
        }

        return CanonicalizeHost(firstSegment);
    }

    private static string CanonicalizeHost(string host)
        => string.Equals(host, RegistryMirrorRewriter.CanonicalDefaultRegistry, StringComparison.OrdinalIgnoreCase)
            ? RegistryMirrorRewriter.DefaultRegistry
            : host;

    private static bool IsCrossRegistry(string sidecarRegistryHost, string? pluginArtifactRegistryHost)
    {
        if (string.IsNullOrWhiteSpace(pluginArtifactRegistryHost))
        {
            return false;
        }

        return !string.Equals(
            CanonicalizeHost(sidecarRegistryHost),
            CanonicalizeHost(pluginArtifactRegistryHost),
            StringComparison.OrdinalIgnoreCase);
    }

    private sealed record ResolvedWorkload(
        WorkloadManifest Manifest,
        WorkloadPrivilegeRequirements Profile,
        IReadOnlyDictionary<string, string?> ResolvedParameters,
        WorkloadDesiredSpec? Spec);

    private sealed record ResolvedPreview
    {
        public required bool Ok { get; init; }
        public string? Error { get; init; }
        public string? ModuleId { get; init; }
        public string? PluginArtifactRegistryHost { get; init; }
        public IReadOnlyList<ResolvedWorkload> Workloads { get; init; } = [];

        public static ResolvedPreview NotOk(string error) => new() { Ok = false, Error = error };

        public static ResolvedPreview OkResult(
            string? pluginTypeId, string? pluginArtifactRegistryHost, IReadOnlyList<ResolvedWorkload> workloads) => new()
        {
            Ok = true,
            ModuleId = pluginTypeId,
            PluginArtifactRegistryHost = pluginArtifactRegistryHost,
            Workloads = workloads,
        };
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Preflight preview provider pinned to the effective provider {Effective} (client requested {Requested}) for {RepositoryId}@{Version}.")]
    private static partial void LogPreviewProviderPinned(ILogger logger, WorkloadProviderId effective, WorkloadProviderId requested, Guid repositoryId, string? version);
}
