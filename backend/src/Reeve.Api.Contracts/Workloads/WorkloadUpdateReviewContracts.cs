using System.Text.Json.Serialization;
using Reeve.Workloads.Abstractions.Contracts;

namespace Reeve.Contracts.Workloads;

/// <summary>The consent projection for upgrading an installed instance to a candidate version. A diff that
/// could not be built reports NOT ok: a blocked diff must never masquerade as an empty all-clear.</summary>
public sealed record WorkloadUpdateDiffResponse
{
    [JsonPropertyName("ok")]
    public required bool Ok { get; init; }

    /// <summary>Human-readable failure reason when <see cref="Ok"/> is false; null on success.</summary>
    [JsonPropertyName("error")]
    public string? Error { get; init; }

    /// <summary>The plugin instance the diff was computed for (echoed for the UI).</summary>
    [JsonPropertyName("pluginInstanceId")]
    public Guid ModuleInstanceId { get; init; }

    /// <summary>The version being upgraded FROM (the installed release), when resolvable.</summary>
    [JsonPropertyName("fromVersion")]
    public string? FromVersion { get; init; }

    /// <summary>The candidate version being previewed (echoed for the UI).</summary>
    [JsonPropertyName("toVersion")]
    public string? ToVersion { get; init; }

    /// <summary>One diff per candidate workload (present-on-both AND added), ordered by workload id.</summary>
    [JsonPropertyName("workloads")]
    public IReadOnlyList<WorkloadUpdateWorkloadDiff> Workloads { get; init; } = [];

    /// <summary>Ids of workloads the candidate adds (absent from the installed manifest), sorted.</summary>
    [JsonPropertyName("addedWorkloadIds")]
    public IReadOnlyList<string> AddedWorkloadIds { get; init; } = [];

    /// <summary>Ids of workloads the candidate removes (present installed, absent in candidate), sorted.</summary>
    [JsonPropertyName("removedWorkloadIds")]
    public IReadOnlyList<string> RemovedWorkloadIds { get; init; } = [];

    /// <summary>True when ANY workload's security-axis diff is an escalation (drives the red re-consent banner).</summary>
    [JsonPropertyName("anySecurityEscalation")]
    public bool AnySecurityEscalation { get; init; }

    /// <summary>True when ANY workload raises its protocol floor past the installed release's version.</summary>
    [JsonPropertyName("anyProtocolFloorRaised")]
    public bool AnyProtocolFloorRaised { get; init; }

    /// <summary>True when ANY workload's protocol tokens could not be parsed, which is a fail-closed park reason.</summary>
    [JsonPropertyName("anyProtocolUnparseable")]
    public bool AnyProtocolUnparseable { get; init; }

    /// <summary>True when ANY workload's PAIR contract moved. A SEPARATE roll-up from the protocol floor on
    /// purpose: the two axes have different peers and remedies, so showing one for the other misinforms.</summary>
    [JsonPropertyName("anyApiSchemaChanged")]
    public bool AnyApiSchemaChanged { get; init; }

    /// <summary>True when ANY workload's declared <c>apiSchema</c> could not be parsed (fail-closed park reason).</summary>
    [JsonPropertyName("anyApiSchemaUnparseable")]
    public bool AnyApiSchemaUnparseable { get; init; }

    /// <summary>True when ANY workload introduces a new required, unsatisfiable parameter.</summary>
    [JsonPropertyName("anyNewRequiredParameters")]
    public bool AnyNewRequiredParameters { get; init; }

    /// <summary>True when the candidate ADDS a workload declaring a red-list element, which needs approval.</summary>
    [JsonPropertyName("anyAddedWorkloadRequiresApproval")]
    public bool AnyAddedWorkloadRequiresApproval { get; init; }

    /// <summary>True when the human consenting must hold the stricter approve permission. New required parameters
    /// block the update but are a configuration prompt, NOT an approval gate.</summary>
    [JsonPropertyName("requiresApprove")]
    public bool RequiresApprove { get; init; }

    /// <summary>Informational, non-blocking notes: volume growth and added non-privileged workloads.</summary>
    [JsonPropertyName("informationalNotes")]
    public IReadOnlyList<string> InformationalNotes { get; init; } = [];

    [JsonPropertyName("instances")]
    public IReadOnlyList<WorkloadUpdateInstanceReview> Instances { get; init; } = [];

    /// <summary>A blocked diff carrying a reason and no workloads.</summary>
    public static WorkloadUpdateDiffResponse Blocked(string error, Guid pluginInstanceId = default, string? toVersion = null) => new()
    {
        Ok = false,
        Error = error,
        ModuleInstanceId = pluginInstanceId,
        ToVersion = toVersion,
    };
}

public sealed record WorkloadUpdateInstanceReview
{
    [JsonPropertyName("moduleInstanceId")] public Guid ModuleInstanceId { get; init; }
    [JsonPropertyName("ok")] public bool Ok { get; init; }
    [JsonPropertyName("error")] public string? Error { get; init; }
    [JsonPropertyName("requiresApprove")] public bool RequiresApprove { get; init; }
    [JsonPropertyName("workloads")] public IReadOnlyList<WorkloadUpdateWorkloadDiff> Workloads { get; init; } = [];
}

/// <summary>The per-workload slice of an update diff. For an ADDED workload the from-fields are null and the
/// security lists are empty, so the addition is reasoned about through its own two flags.</summary>
public sealed record WorkloadUpdateWorkloadDiff
{
    [JsonPropertyName("workloadId")]
    public required string WorkloadId { get; init; }

    /// <summary>True when this workload is present in the candidate but absent from the installed manifest.</summary>
    [JsonPropertyName("isAdded")]
    public required bool IsAdded { get; init; }

    /// <summary>The installed image digest, or null for an added workload.</summary>
    [JsonPropertyName("fromDigest")]
    public string? FromDigest { get; init; }

    /// <summary>The candidate image digest.</summary>
    [JsonPropertyName("toDigest")]
    public required string ToDigest { get; init; }

    /// <summary>True when the image digest changed (never for an added workload — the addition is IsAdded).</summary>
    [JsonPropertyName("digestChanged")]
    public bool DigestChanged { get; init; }

    /// <summary>The security-axis verdict wire token: <c>Unchanged</c>|<c>Narrowing</c>|<c>Escalation</c>.</summary>
    [JsonPropertyName("securityChange")]
    public required string SecurityChange { get; init; }

    /// <summary>Human-readable descriptions of security-axis fields that INCREASED (rendered red — re-consent).</summary>
    [JsonPropertyName("escalations")]
    public IReadOnlyList<string> Escalations { get; init; } = [];

    /// <summary>Human-readable descriptions of security-axis fields that DECREASED (narrowings — informational).</summary>
    [JsonPropertyName("narrowings")]
    public IReadOnlyList<string> Narrowings { get; init; } = [];

    /// <summary>Informational, never-escalation change notes: volume growth, additions and removals.</summary>
    [JsonPropertyName("informationalChanges")]
    public IReadOnlyList<string> InformationalChanges { get; init; } = [];

    /// <summary>The CODED consent itemization, projected from the ONE catalog the install preview uses too. It
    /// sits ALONGSIDE the escalation list, which is this one's danger-only prose projection.</summary>
    [JsonPropertyName("addedPrivileges")]
    public IReadOnlyList<ConsentPrivilegeItem> AddedPrivileges { get; init; } = [];

    [JsonPropertyName("fromProtocolVersion")]
    public string? FromProtocolVersion { get; init; }

    [JsonPropertyName("toProtocolVersion")]
    public string? ToProtocolVersion { get; init; }

    /// <summary>True when the candidate's minimum supported protocol exceeds the installed release's version.</summary>
    [JsonPropertyName("protocolFloorRaised")]
    public required bool ProtocolFloorRaised { get; init; }

    /// <summary>True when a protocol version token could not be parsed as a non-negative integer (fail-closed).</summary>
    [JsonPropertyName("protocolUnparseable")]
    public required bool ProtocolUnparseable { get; init; }

    /// <summary>The installed release's declared pair contract; null when undeclared.</summary>
    [JsonPropertyName("fromApiSchema")]
    public string? FromApiSchema { get; init; }

    /// <summary>The candidate release's declared pair contract; null when undeclared.</summary>
    [JsonPropertyName("toApiSchema")]
    public string? ToApiSchema { get; init; }

    /// <summary>True when the pair contract moved between two DECLARED values (either direction).</summary>
    [JsonPropertyName("apiSchemaChanged")]
    public required bool ApiSchemaChanged { get; init; }

    /// <summary>True when a declared <c>apiSchema</c> token could not be parsed (fail-closed).</summary>
    [JsonPropertyName("apiSchemaUnparseable")]
    public required bool ApiSchemaUnparseable { get; init; }

    /// <summary>Names of candidate parameters that are required, undefaulted and unsatisfiable. Sorted.</summary>
    [JsonPropertyName("newRequiredParameters")]
    public IReadOnlyList<string> NewRequiredParameters { get; init; } = [];

    /// <summary>For an ADDED workload, whether it declares any red-list element needing approval.</summary>
    [JsonPropertyName("addedWorkloadRequiresApproval")]
    public required bool AddedWorkloadRequiresApproval { get; init; }

    /// <summary>The four axes the INSTALLED manifest declared; null for an added workload.</summary>
    [JsonPropertyName("fromResources")]
    public WorkloadUpdateResourceValues? FromResources { get; init; }

    /// <summary>The four axes the CANDIDATE manifest declares.</summary>
    [JsonPropertyName("toResources")]
    public WorkloadUpdateResourceValues? ToResources { get; init; }

    /// <summary>True when a DECLARATION moved between versions, compared numerically — never when the environment
    /// merely differs from the manifest.</summary>
    [JsonPropertyName("resourcesChanged")]
    public bool ResourcesChanged { get; init; }

    /// <summary>The operator's stored overrides; null when they hold none, in which case nothing is adoptable.</summary>
    [JsonPropertyName("operatorResourceOverrides")]
    public WorkloadUpdateResourceValues? OperatorResourceOverrides { get; init; }
}

/// <summary>The version held back, the reasons that parked it, and when it was first detected. Returned only
/// when a pending-approval version exists; the endpoint answers 204 with no body when nothing is parked.</summary>
public sealed record WorkloadUpdateParkedResponse
{
    [JsonPropertyName("pluginInstanceId")]
    public required Guid ModuleInstanceId { get; init; }

    /// <summary>The upstream version detected and held back awaiting operator approval.</summary>
    [JsonPropertyName("pendingApprovalVersion")]
    public required string PendingApprovalVersion { get; init; }

    /// <summary>The anomalies/park reasons that caused the park, as their code strings (best-effort parsed), or empty.</summary>
    [JsonPropertyName("parkReasons")]
    public IReadOnlyList<string> ParkReasons { get; init; } = [];

    /// <summary>When the parked version was first detected: the park-age escalation anchor.</summary>
    [JsonPropertyName("detectedAtUtc")]
    public required DateTimeOffset DetectedAtUtc { get; init; }
}
