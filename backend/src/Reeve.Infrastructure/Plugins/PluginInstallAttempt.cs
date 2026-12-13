using Reeve.Application.Configuration;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Secrets;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;
using WorkloadInstance = Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginInstallAttempt(
    Guid actorUserId,
    PluginRepository repo,
    PluginRepositoryRelease release,
    ManifestDocument manifest,
    InstallPluginFromRepositoryRequest request,
    bool isAutoUpdate,
    CapabilityCaller caller,
    CancellationToken installLockLost)
{
    public Guid ActorUserId => actorUserId;

    public PluginRepository Repo => repo;

    public PluginRepositoryRelease Release => release;

    public ManifestDocument Manifest => manifest;

    public InstallPluginFromRepositoryRequest Request { get; set; } = request;

    public bool IsAutoUpdate => isAutoUpdate;

    public CapabilityCaller Caller => caller;

    public CancellationToken InstallLockLost => installLockLost;

    public bool IsWasm => manifest.Loader == Reeve.PluginAbstractions.PluginLoaderKind.Wasm;

    public string EntryAssetName => (IsWasm ? manifest.ModuleAssetName : manifest.DllAssetName) ?? string.Empty;

    public bool IsList => manifest.Builds is not null;

    public string? PlacementPoolId { get; set; }

    public PluginInstance? TargetInstance { get; set; }

    public IReadOnlyList<PluginInstance> TypeInstances { get; set; } = [];

    public IReadOnlyList<WorkloadInstance> TargetWorkloadRows { get; set; } = [];

    public bool TargetHasWorkloads => TargetWorkloadRows.Count > 0;

    public Dictionary<Guid, IReadOnlyList<WorkloadInstance>> WorkloadRowsByInstance { get; } = [];

    public List<PluginInstance> InstancesWithWorkloads { get; } = [];

    public bool InterceptForWorkloadUpdate { get; set; }

    public WorkloadSecretBindingPolicy.WorkloadChange[] WorkloadBindingChanges { get; set; } = [];

    public IReadOnlyDictionary<string, WorkloadSecretBindingPolicy.EffectiveParameters> WorkloadCandidates { get; set; } =
        new Dictionary<string, WorkloadSecretBindingPolicy.EffectiveParameters>(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, string?>> EffectiveParameters { get; set; } =
        new Dictionary<string, IReadOnlyDictionary<string, string?>>(StringComparer.Ordinal);

    public bool DeploymentRequiresApproval { get; set; }

    public Reeve.Domain.Workloads.ConsentedDeploymentProfile? CandidateConsent { get; set; }

    public IReadOnlyList<string> GrantedCodes { get; set; } = [];

    public IReadOnlyList<string> GrantedDeviceTypes { get; set; } = [];

    public IReadOnlyList<string> GrantedHosts { get; set; } = [];

    public string TargetDir { get; set; } = string.Empty;

    public string TargetPath { get; set; } = string.Empty;

    public object Refusal(string reason) => new { repo.Slug, release.Version, reason };

    public AuditEntry ReleaseEntry(string action, object metadata)
        => new(actorUserId, action, PluginRepositoryService.RepositoryReleaseEntityType, release.Id, metadata);

    public AuditEntry Failed(object metadata) => ReleaseEntry(PluginRepositoryService.InstallFailedAction, metadata);

    public InstallPluginFromRepositoryResponse Response(
        bool requiresRestart = false, Guid? workloadUpdateIntentId = null, string? hostUpgradeReason = null, string? artifactRejectedReason = null)
        => new(
            manifest.PluginTypeId, release.Version, TargetPath,
            RequiresRestart: requiresRestart,
            WorkloadUpdateIntentId: workloadUpdateIntentId,
            HostUpgradeReason: hostUpgradeReason,
            ArtifactRejectedReason: artifactRejectedReason);
}

internal sealed record StagedPluginArtifact(string StagedPath, byte[]? OciLayerBlob, SignatureVerificationResult Signature);

internal sealed record CommittedPluginGrant(PluginGrant Grant, PluginGrantBeforeStagedUpdate? BeforeStagedUpdate);
