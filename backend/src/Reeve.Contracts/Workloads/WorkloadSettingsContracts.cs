using System.Text.Json;
using System.Text.Json.Serialization;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;

namespace Reeve.Contracts.Workloads;

public sealed record WorkloadProvidersConfig
{
    [JsonPropertyName("providers")]
    public IReadOnlyDictionary<WorkloadProviderId, JsonElement> Providers { get; init; }
        = new Dictionary<WorkloadProviderId, JsonElement>();
}

public sealed record WorkloadOrchestratorConfig
{
    [JsonPropertyName("provider")]
    public WorkloadProviderId? Provider { get; init; }

    [JsonPropertyName("allowUnpinnedImages")]
    public bool AllowUnpinnedImages { get; init; }

    [JsonPropertyName("mirrors")]
    public IReadOnlyList<RegistryMirror> Mirrors { get; init; } = [];
}

public sealed record WorkloadSettingsResponse
{
    [JsonPropertyName("effectiveProvider")]
    public required WorkloadProviderId EffectiveProvider { get; init; }

    [JsonPropertyName("autoDetected")]
    public required bool AutoDetected { get; init; }

    [JsonPropertyName("providers")]
    public required IReadOnlyList<WorkloadProviderInfo> Providers { get; init; }

    [JsonPropertyName("workloadProviders")]
    public required WorkloadProvidersConfig WorkloadProviders { get; init; }

    [JsonPropertyName("workloadOrchestrator")]
    public required WorkloadOrchestratorConfig WorkloadOrchestrator { get; init; }

    [JsonPropertyName("reconciliationPaused")]
    public required bool ReconciliationPaused { get; init; }

    [JsonPropertyName("managed")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkloadManagedState? Managed { get; init; }
}

public sealed record WorkloadManagedActiveVersion
{
    [JsonPropertyName("version")]
    public required int Version { get; init; }

    [JsonPropertyName("sha")]
    public required string Sha { get; init; }

    [JsonPropertyName("activatedAtUtc")]
    public required DateTimeOffset ActivatedAtUtc { get; init; }
}

public sealed record WorkloadManagedPending
{
    [JsonPropertyName("code")]
    public required string Code { get; init; }

    [JsonPropertyName("reason")]
    public required string Reason { get; init; }

    [JsonPropertyName("sinceUtc")]
    public required DateTimeOffset SinceUtc { get; init; }
}

public sealed record WorkloadManagedFeatureState
{
    [JsonPropertyName("feature")]
    public required string Feature { get; init; }

    [JsonPropertyName("declaredSha")]
    public string? DeclaredSha { get; init; }

    [JsonPropertyName("declarationError")]
    public string? DeclarationError { get; init; }

    [JsonPropertyName("active")]
    public WorkloadManagedActiveVersion? Active { get; init; }

    [JsonPropertyName("pending")]
    public WorkloadManagedPending? Pending { get; init; }

    [JsonPropertyName("notServedReason")]
    public string? NotServedReason { get; init; }
}

public sealed record WorkloadProviderSwitchPendingState
{
    [JsonPropertyName("declaredTarget")]
    public required string DeclaredTarget { get; init; }

    [JsonPropertyName("activeProvider")]
    public string? ActiveProvider { get; init; }

    [JsonPropertyName("code")]
    public string? Code { get; init; }

    [JsonPropertyName("reason")]
    public string? Reason { get; init; }

    [JsonPropertyName("sinceUtc")]
    public DateTimeOffset? SinceUtc { get; init; }
}

public sealed record WorkloadManagedSecret
{
    public const string FormInline = "inline";

    public const string FormFile = "file";

    public const string FormReference = "reference";

    [JsonPropertyName("feature")]
    public required string Feature { get; init; }

    [JsonPropertyName("field")]
    public required string Field { get; init; }

    [JsonPropertyName("form")]
    public required string Form { get; init; }

    [JsonPropertyName("reference")]
    public string? Reference { get; init; }
}

public sealed record WorkloadManagedState
{
    [JsonPropertyName("providers")]
    public WorkloadManagedFeatureState? Providers { get; init; }

    [JsonPropertyName("orchestrator")]
    public WorkloadManagedFeatureState? Orchestrator { get; init; }

    [JsonPropertyName("configuredProviders")]
    public IReadOnlyList<string>? ConfiguredProviders { get; init; }

    [JsonPropertyName("switchPending")]
    public WorkloadProviderSwitchPendingState? SwitchPending { get; init; }

    [JsonPropertyName("secrets")]
    public IReadOnlyList<WorkloadManagedSecret> Secrets { get; init; } = [];
}

public sealed record WorkloadReconciliationPausedRequest
{
    [JsonPropertyName("paused")]
    public required bool Paused { get; init; }
}

public sealed record WorkloadBlockingVolume
{
    [JsonPropertyName("id")]
    public required Guid Id { get; init; }

    [JsonPropertyName("pluginTypeId")]
    public required string PluginTypeId { get; init; }

    [JsonPropertyName("workloadId")]
    public required string WorkloadId { get; init; }

    [JsonPropertyName("volumeId")]
    public required string VolumeId { get; init; }
}

public sealed record WorkloadProviderInUseEntry
{
    [JsonPropertyName("provider")]
    public required WorkloadProviderId Provider { get; init; }

    [JsonPropertyName("reason")]
    public required string Reason { get; init; }

    [JsonPropertyName("instances")]
    public required IReadOnlyList<WorkloadProviderSwitchBlocker> Instances { get; init; }

    [JsonPropertyName("volumes")]
    public required IReadOnlyList<WorkloadBlockingVolume> Volumes { get; init; }
}

public sealed record WorkloadSettingsRefusalResponse
{
    public const string ProviderSwitchBlocked = "provider_switch_blocked";

    public const string ProviderInUse = "provider_in_use";

    [JsonPropertyName("code")]
    public required string Code { get; init; }

    [JsonPropertyName("message")]
    public required string Message { get; init; }

    [JsonPropertyName("currentProvider")]
    public WorkloadProviderId? CurrentProvider { get; init; }

    [JsonPropertyName("requestedProvider")]
    public WorkloadProviderId? RequestedProvider { get; init; }

    [JsonPropertyName("blockingInstances")]
    public IReadOnlyList<WorkloadProviderSwitchBlocker> BlockingInstances { get; init; } = [];

    [JsonPropertyName("entries")]
    public IReadOnlyList<WorkloadProviderInUseEntry> Entries { get; init; } = [];
}
