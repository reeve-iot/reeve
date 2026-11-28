using Reeve.Infrastructure.Workloads.Update;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Domain;

namespace Reeve.Infrastructure.Tests.Workloads.Update;

public sealed record ReeveDeploymentScenario
{
    public required string Name { get; init; }

    public required string Description { get; init; }

    public required DeploymentManifest Previous { get; init; }

    public required DeploymentManifest Candidate { get; init; }

    public required DeploymentPermitOutcome ExpectedOutcome { get; init; }

    public required IReadOnlyCollection<DeploymentParkReasonKind> ExpectedParkReasonKinds { get; init; }

    public required bool ExpectsInformationalNotes { get; init; }

    public IReadOnlyCollection<string> ExpectedNoteSubstrings { get; init; } = [];

    public static ReeveDeploymentScenario Simple(
        string name,
        string description,
        DeploymentManifest previous,
        DeploymentManifest candidate,
        DeploymentPermitOutcome expectedOutcome,
        IReadOnlyCollection<DeploymentParkReasonKind>? expectedParkReasonKinds = null,
        bool expectsInformationalNotes = false,
        IReadOnlyCollection<string>? expectedNoteSubstrings = null)
        => new()
        {
            Name = name,
            Description = description,
            Previous = previous,
            Candidate = candidate,
            ExpectedOutcome = expectedOutcome,
            ExpectedParkReasonKinds = expectedParkReasonKinds ?? [],
            ExpectsInformationalNotes = expectsInformationalNotes,
            ExpectedNoteSubstrings = expectedNoteSubstrings ?? [],
        };

    public WorkloadDeploymentDiff Diff()
        => WorkloadDeploymentDiff.Compute(
            Previous, RequirementsOf(Previous), NoResolvedParameters, Candidate, RequirementsOf(Candidate));

    public DeploymentPermitFacts Facts() => DeploymentPermitFacts.FromDiff(Diff());

    public DeploymentPermitDecision Evaluate(IDeploymentPermitContributor contributor)
        => DeploymentPermitEvaluator.EvaluateWith(contributor, Facts(), Candidate);

    public IReadOnlyList<string> Mismatches(DeploymentPermitDecision actual)
    {
        var mismatches = new List<string>();
        if (actual.Outcome != ExpectedOutcome)
        {
            mismatches.Add($"Outcome: expected {ExpectedOutcome}, got {actual.Outcome}.");
        }

        var actualKinds = actual.ParkReasons.Select(r => r.Kind).ToHashSet();
        var missing = ExpectedParkReasonKinds.Where(k => !actualKinds.Contains(k)).ToList();
        var unexpected = actualKinds.Where(k => !ExpectedParkReasonKinds.Contains(k)).ToList();
        if (missing.Count > 0)
        {
            mismatches.Add("Park reasons missing: " + string.Join(", ", missing) + ".");
        }

        if (unexpected.Count > 0)
        {
            mismatches.Add("Park reasons unexpected: " + string.Join(", ", unexpected) + ".");
        }

        if (actual.InformationalNotes.Count > 0 != ExpectsInformationalNotes)
        {
            mismatches.Add($"Informational notes: expected {(ExpectsInformationalNotes ? "some" : "none")}, got {actual.InformationalNotes.Count}.");
        }

        foreach (var expected in ExpectedNoteSubstrings.Where(e => !actual.InformationalNotes.Any(n => n.Contains(e, StringComparison.Ordinal))))
        {
            mismatches.Add($"No note contains '{expected}': [{string.Join(" | ", actual.InformationalNotes)}].");
        }

        return mismatches;
    }

    public static IReadOnlyDictionary<string, WorkloadPrivilegeRequirements> RequirementsOf(DeploymentManifest manifest)
        => manifest.Workloads.ToDictionary(
            w => w.Id,
            w => WorkloadPrivilegeRequirements.FromWorkload(w, NoResolvedValues),
            StringComparer.Ordinal);

    public static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string?>> NoResolvedParameters =
        new Dictionary<string, IReadOnlyDictionary<string, string?>>(StringComparer.Ordinal);

    private static readonly IReadOnlyDictionary<string, string> NoResolvedValues =
        new Dictionary<string, string>(StringComparer.Ordinal);
}
