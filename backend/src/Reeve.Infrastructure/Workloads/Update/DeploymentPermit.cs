using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Infrastructure.Workloads.Extension;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.PluginDeployment;

namespace Reeve.Infrastructure.Workloads.Update;

public enum DeploymentPermitOutcome
{
    AutoApprove = 0,
    Park = 1,
}

public enum DeploymentPermitAxis
{
    Consent = 0,
    Feasibility = 1,
}

public enum DeploymentParkReasonKind
{
    SecurityEscalation = 0,
    ProtocolFloorRaise = 1,
    UnparseableProtocol = 2,
    NewRequiredParameters = 3,
    WorkloadAdded = 4,
    ApiSchemaChange = 5,
    UnparseableApiSchema = 6,
}

public static class DeploymentParkReasonKindExtensions
{
    public static DeploymentPermitAxis Axis(this DeploymentParkReasonKind kind) => kind switch
    {
        DeploymentParkReasonKind.ProtocolFloorRaise => DeploymentPermitAxis.Feasibility,
        _ => DeploymentPermitAxis.Consent,
    };
}

public sealed record DeploymentParkReason
{
    public required DeploymentParkReasonKind Kind { get; init; }

    public required string Detail { get; init; }

    public required IReadOnlyList<string> Fields { get; init; }

    public DeploymentPermitAxis Axis => Kind.Axis();
}

public sealed record DeploymentPermitDecision
{
    public required DeploymentPermitOutcome Outcome { get; init; }

    public required IReadOnlyList<DeploymentParkReason> ParkReasons { get; init; }

    public required IReadOnlyList<string> InformationalNotes { get; init; }

    public IReadOnlyList<DeploymentParkReason> FeasibilityReasons
        => ParkReasons.Where(r => r.Axis == DeploymentPermitAxis.Feasibility).ToList();

    public IReadOnlyList<DeploymentParkReason> ConsentReasons
        => ParkReasons.Where(r => r.Axis == DeploymentPermitAxis.Consent).ToList();

    public bool IsInfeasible => ParkReasons.Any(r => r.Axis == DeploymentPermitAxis.Feasibility);
}

public interface IDeploymentPermitContributor
{
    DeploymentPermitContribution Contribute(DeploymentPermitFacts facts);

    string? DescribeRefusal(
        DeploymentPermitDecision decision, DeploymentPermitFacts facts, string? installedVersion, string candidateVersion);
}

public sealed record DeploymentPermitContribution
{
    public IReadOnlyList<DeploymentParkReason> ParkReasons { get; init; } = [];

    public IReadOnlyList<string> InformationalNotes { get; init; } = [];

    public static readonly DeploymentPermitContribution None = new();
}

public sealed record DeploymentPermitWorkloadFacts
{
    public required string WorkloadId { get; init; }

    public required bool IsAdded { get; init; }

    public required RequirementChangeKind Security { get; init; }

    public IReadOnlyList<string> EscalatedFields { get; init; } = [];

    public IReadOnlyList<string> NarrowedFields { get; init; } = [];

    public IReadOnlyList<string> VolumeNotes { get; init; } = [];

    public IReadOnlyList<string> NewRequiredParameters { get; init; } = [];

    public string? FromProtocolVersion { get; init; }

    public string? FromProtocolMinSupported { get; init; }

    public string? ToProtocolVersion { get; init; }

    public string? ToProtocolMinSupported { get; init; }

    public bool ProtocolFloorRaised { get; init; }

    public bool ProtocolUnparseable { get; init; }

    public string? FromApiSchema { get; init; }

    public string? ToApiSchema { get; init; }

    public bool ApiSchemaChanged { get; init; }

    public bool ApiSchemaUnparseable { get; init; }
}

public sealed record DeploymentPermitFacts
{
    public required IReadOnlyList<DeploymentPermitWorkloadFacts> Workloads { get; init; }

    public IReadOnlyList<string> RemovedWorkloadIds { get; init; } = [];

    public bool AnySecurityEscalation => Workloads.Any(w => w.Security == RequirementChangeKind.Escalation);

    public bool AnyNewRequiredParameters => Workloads.Any(w => w.NewRequiredParameters.Count > 0);

    public IReadOnlyList<string> VolumeNotes => Workloads
        .SelectMany(w => w.VolumeNotes.Select(note => $"[{w.WorkloadId}] {note}"))
        .Distinct(StringComparer.Ordinal)
        .Order(StringComparer.Ordinal)
        .ToList();

    public static DeploymentPermitFacts FromDiff(WorkloadDeploymentDiff diff)
    {
        ArgumentNullException.ThrowIfNull(diff);
        return new DeploymentPermitFacts
        {
            Workloads = diff.Workloads.Select(w =>
            {
                var axes = ReeveWorkloadAxes.Compute(w);
                return new DeploymentPermitWorkloadFacts
                {
                    WorkloadId = w.WorkloadId,
                    IsAdded = w.IsAdded,
                    Security = w.RequirementsDiff.Security,
                    EscalatedFields = w.RequirementsDiff.EscalatedFields,
                    NarrowedFields = w.RequirementsDiff.NarrowedFields,
                    VolumeNotes = w.RequirementsDiff.VolumeNotes,
                    NewRequiredParameters = w.NewRequiredParameters,
                    FromProtocolVersion = axes.FromProtocolVersion,
                    FromProtocolMinSupported = axes.FromProtocolMinSupported,
                    ToProtocolVersion = axes.ToProtocolVersion,
                    ToProtocolMinSupported = axes.ToProtocolMinSupported,
                    ProtocolFloorRaised = axes.ProtocolFloorRaised,
                    ProtocolUnparseable = axes.ProtocolUnparseable,
                    FromApiSchema = axes.FromApiSchema,
                    ToApiSchema = axes.ToApiSchema,
                    ApiSchemaChanged = axes.ApiSchemaChanged,
                    ApiSchemaUnparseable = axes.ApiSchemaUnparseable,
                };
            }).ToList(),
            RemovedWorkloadIds = diff.RemovedWorkloadIds,
        };
    }

    public static DeploymentPermitFacts FromPreview(WorkloadUpdateDiffResponse preview, DeploymentManifest candidate)
    {
        ArgumentNullException.ThrowIfNull(preview);
        ArgumentNullException.ThrowIfNull(candidate);
        return new DeploymentPermitFacts
        {
            Workloads = preview.Workloads.Select(w =>
            {
                var axes = ReeveWorkloadAxes.Compute(w.IsAdded, w.FromExtensions, w.ToExtensions, w.PreviousUnreadable);
                return new DeploymentPermitWorkloadFacts
                {
                    WorkloadId = w.WorkloadId,
                    IsAdded = w.IsAdded,
                    Security = Enum.TryParse<RequirementChangeKind>(w.SecurityChange, out var kind)
                        ? kind
                        : RequirementChangeKind.Escalation,
                    EscalatedFields = w.Escalations,
                    NarrowedFields = w.Narrowings,
                    VolumeNotes = w.InformationalChanges,
                    NewRequiredParameters = w.NewRequiredParameters,
                    FromProtocolVersion = axes.FromProtocolVersion,
                    ToProtocolVersion = axes.ToProtocolVersion,
                    ToProtocolMinSupported = CandidateMinSupported(candidate, w.WorkloadId),
                    ProtocolFloorRaised = axes.ProtocolFloorRaised,
                    ProtocolUnparseable = axes.ProtocolUnparseable,
                    FromApiSchema = axes.FromApiSchema,
                    ToApiSchema = axes.ToApiSchema,
                    ApiSchemaChanged = axes.ApiSchemaChanged,
                    ApiSchemaUnparseable = axes.ApiSchemaUnparseable,
                };
            }).ToList(),
            RemovedWorkloadIds = preview.RemovedWorkloadIds,
        };
    }

    private static string? CandidateMinSupported(DeploymentManifest candidate, string workloadId)
        => candidate.Workloads.FirstOrDefault(w => string.Equals(w.Id, workloadId, StringComparison.Ordinal)) is { } workload
            ? ReeveWorkloadExtension.Read(workload.Extensions).Protocol.MinSupported
            : null;
}

public static class DeploymentPermitEvaluator
{
    public static DeploymentPermitDecision EvaluateWith(
        this IDeploymentPermitContributor contributor, DeploymentPermitFacts facts, DeploymentManifest candidate)
    {
        ArgumentNullException.ThrowIfNull(contributor);
        return Evaluate(facts, candidate, contributor.Contribute(facts));
    }

    public static DeploymentPermitDecision Evaluate(
        DeploymentPermitFacts facts,
        DeploymentManifest candidate,
        DeploymentPermitContribution contribution)
    {
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(contribution);

        var reasons = new List<DeploymentParkReason>(contribution.ParkReasons);

        var escalatedFields = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var w in facts.Workloads.Where(w => !w.IsAdded && w.Security == RequirementChangeKind.Escalation))
        {
            foreach (var field in w.EscalatedFields)
                escalatedFields.Add($"[{w.WorkloadId}] {field}");
            if (w.EscalatedFields.Count == 0)
                escalatedFields.Add($"[{w.WorkloadId}]");
        }
        if (escalatedFields.Count > 0)
        {
            reasons.Add(new DeploymentParkReason
            {
                Kind = DeploymentParkReasonKind.SecurityEscalation,
                Detail = $"Security escalation on {DescribeCount(escalatedFields.Count, "field")}: "
                    + string.Join("; ", escalatedFields),
                Fields = escalatedFields.ToList(),
            });
        }

        var newParamFields = new SortedSet<string>(
            facts.Workloads.SelectMany(w => w.NewRequiredParameters), StringComparer.Ordinal);
        if (newParamFields.Count > 0)
        {
            reasons.Add(new DeploymentParkReason
            {
                Kind = DeploymentParkReasonKind.NewRequiredParameters,
                Detail = $"New required {DescribeCount(newParamFields.Count, "parameter")}: "
                    + string.Join(", ", newParamFields),
                Fields = newParamFields.ToList(),
            });
        }

        var addedApprovalIds = new SortedSet<string>(
            facts.Workloads.Where(w => w.IsAdded && AddedWorkloadRequiresApproval(candidate, w.WorkloadId)).Select(w => w.WorkloadId),
            StringComparer.Ordinal);
        if (addedApprovalIds.Count > 0)
        {
            reasons.Add(new DeploymentParkReason
            {
                Kind = DeploymentParkReasonKind.WorkloadAdded,
                Detail = $"New {DescribeCount(addedApprovalIds.Count, "workload")} requiring approval: "
                    + string.Join(", ", addedApprovalIds),
                Fields = addedApprovalIds.ToList(),
            });
        }

        reasons.Sort((a, b) => a.Kind.CompareTo(b.Kind));

        return new DeploymentPermitDecision
        {
            Outcome = reasons.Count > 0 ? DeploymentPermitOutcome.Park : DeploymentPermitOutcome.AutoApprove,
            ParkReasons = reasons,
            InformationalNotes = BuildInformationalNotes(facts, candidate, contribution.InformationalNotes),
        };
    }

    public static bool AddedWorkloadRequiresApproval(DeploymentManifest candidate, string workloadId)
    {
        var workload = candidate.Workloads.FirstOrDefault(w => string.Equals(w.Id, workloadId, StringComparison.Ordinal));
        return workload is null || WorkloadConsentGate.RequiresApproval(workload);
    }

    private static List<string> BuildInformationalNotes(
        DeploymentPermitFacts facts, DeploymentManifest candidate, IReadOnlyList<string> hostNotes)
    {
        var notes = new SortedSet<string>(hostNotes, StringComparer.Ordinal);

        foreach (var note in facts.VolumeNotes)
            notes.Add(note);

        foreach (var w in facts.Workloads.Where(w => w.Security == RequirementChangeKind.Narrowing))
        {
            foreach (var field in w.NarrowedFields)
                notes.Add($"[{w.WorkloadId}] narrowed: {field}");
        }

        foreach (var w in facts.Workloads.Where(w => w.IsAdded && !AddedWorkloadRequiresApproval(candidate, w.WorkloadId)))
            notes.Add($"[{w.WorkloadId}] new workload added");

        foreach (var id in facts.RemovedWorkloadIds)
            notes.Add($"[{id}] workload dropped by the new version: the update tears it down and keeps its volumes");

        return notes.ToList();
    }

    private static string DescribeCount(int count, string noun)
        => count == 1 ? $"1 {noun}" : $"{count} {noun}s";
}
