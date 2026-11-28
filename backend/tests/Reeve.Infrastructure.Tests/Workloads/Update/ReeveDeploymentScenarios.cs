using Reeve.Domain.Workloads;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Infrastructure.Workloads.Update;
using Reeve.Workloads.DeploymentFixtures;
using static Reeve.Workloads.DeploymentFixtures.DeploymentManifestBuilder;

namespace Reeve.Infrastructure.Tests.Workloads.Update;

public static class ReeveDeploymentScenarios
{
    private static readonly IReadOnlyCollection<DeploymentParkReasonKind> NoParkReasons =
        Array.Empty<DeploymentParkReasonKind>();

    public static WorkloadExtensions Reeve(string version, string minSupported, string? apiSchema = null)
    {
        var pair = apiSchema is null ? string.Empty : ",\"apiSchema\":\"" + apiSchema + "\"";
        return Extensions(
            "{\"reeve\":{\"protocol\":{\"version\":\"" + version + "\",\"minSupported\":\"" + minSupported + "\"}" + pair + "}}");
    }

    public static readonly ReeveDeploymentScenario ProtocolFloorRaise =
        ReeveDeploymentScenario.Simple(
            name: "protocol-floor-raise",
            description: "Candidate raises protocol.minSupported to 2 above the installed version 1 — floor raise, PARKS.",
            previous: Manifest(Workload(extensions: Reeve("1", "1"))),
            candidate: Manifest(Workload(extensions: Reeve("2", "2"))),
            expectedOutcome: DeploymentPermitOutcome.Park,
            expectedParkReasonKinds: new[] { DeploymentParkReasonKind.ProtocolFloorRaise });

    public static readonly ReeveDeploymentScenario ProtocolNonRaise =
        ReeveDeploymentScenario.Simple(
            name: "protocol-non-raise",
            description: "Candidate bumps protocol.version to 2 but keeps minSupported at 1 (≤ installed 1) — not a floor raise, auto-applies.",
            previous: Manifest(Workload(extensions: Reeve("1", "1"))),
            candidate: Manifest(Workload(extensions: Reeve("2", "1"))),
            expectedOutcome: DeploymentPermitOutcome.AutoApprove);

    public static readonly ReeveDeploymentScenario UnparseableProtocol =
        ReeveDeploymentScenario.Simple(
            name: "unparseable-protocol",
            description: "Candidate protocol.minSupported is unparseable ('not-a-number') — PARKS fail-closed.",
            previous: Manifest(Workload(extensions: Reeve("1", "1"))),
            candidate: Manifest(Workload(extensions: Reeve("1", "not-a-number"))),
            expectedOutcome: DeploymentPermitOutcome.Park,
            expectedParkReasonKinds: new[] { DeploymentParkReasonKind.UnparseableProtocol });

    public static readonly ReeveDeploymentScenario ApiSchemaRaise =
        ReeveDeploymentScenario.Simple(
            name: "api-schema-raise",
            description: "Session protocol stays {1,1}; the pair contract (apiSchema) rises 1 → 2 — PARKS on the pair axis alone.",
            previous: Manifest(Workload(extensions: Reeve("1", "1", "1"))),
            candidate: Manifest(Workload(extensions: Reeve("1", "1", "2"))),
            expectedOutcome: DeploymentPermitOutcome.Park,
            expectedParkReasonKinds: new[] { DeploymentParkReasonKind.ApiSchemaChange });

    public static readonly ReeveDeploymentScenario ApiSchemaUnchanged =
        ReeveDeploymentScenario.Simple(
            name: "api-schema-unchanged",
            description: "Both releases declare the same pair contract (apiSchema 2) — no dialect movement, auto-applies.",
            previous: Manifest(Workload(extensions: Reeve("1", "1", "2"))),
            candidate: Manifest(Workload(digest: Digest('b'), extensions: Reeve("1", "1", "2"))),
            expectedOutcome: DeploymentPermitOutcome.AutoApprove,
            expectedParkReasonKinds: NoParkReasons,
            expectsInformationalNotes: true);

    public static readonly ReeveDeploymentScenario ApiSchemaLowered =
        ReeveDeploymentScenario.Simple(
            name: "api-schema-lowered",
            description: "The pair contract drops 2 → 1 — the same mixed-pair hazard as a raise, PARKS.",
            previous: Manifest(Workload(extensions: Reeve("1", "1", "2"))),
            candidate: Manifest(Workload(extensions: Reeve("1", "1", "1"))),
            expectedOutcome: DeploymentPermitOutcome.Park,
            expectedParkReasonKinds: new[] { DeploymentParkReasonKind.ApiSchemaChange });

    public static readonly ReeveDeploymentScenario ApiSchemaUndeclared =
        ReeveDeploymentScenario.Simple(
            name: "api-schema-undeclared",
            description: "Neither release declares apiSchema (a plugin without one) — the pair axis is inert, auto-applies.",
            previous: Manifest(Workload(extensions: Reeve("1", "1"))),
            candidate: Manifest(Workload(digest: Digest('b'), extensions: Reeve("1", "1"))),
            expectedOutcome: DeploymentPermitOutcome.AutoApprove,
            expectedParkReasonKinds: NoParkReasons,
            expectsInformationalNotes: true);

    public static readonly ReeveDeploymentScenario ApiSchemaFirstDeclaration =
        ReeveDeploymentScenario.Simple(
            name: "api-schema-first-declaration",
            description: "The candidate declares a pair contract where the installed release declared none — informational, auto-applies.",
            previous: Manifest(Workload(extensions: Reeve("1", "1"))),
            candidate: Manifest(Workload(extensions: Reeve("1", "1", "1"))),
            expectedOutcome: DeploymentPermitOutcome.AutoApprove,
            expectsInformationalNotes: true,
            expectedNoteSubstrings: new[] { "pair contract" });

    public static readonly ReeveDeploymentScenario UnparseableApiSchema =
        ReeveDeploymentScenario.Simple(
            name: "unparseable-api-schema",
            description: "Candidate apiSchema is unparseable ('not-a-number') — PARKS fail-closed on the pair axis.",
            previous: Manifest(Workload(extensions: Reeve("1", "1", "1"))),
            candidate: Manifest(Workload(extensions: Reeve("1", "1", "not-a-number"))),
            expectedOutcome: DeploymentPermitOutcome.Park,
            expectedParkReasonKinds: new[] { DeploymentParkReasonKind.UnparseableApiSchema });

    public static readonly IReadOnlyList<ReeveDeploymentScenario> All =
    [
        ProtocolFloorRaise,
        ProtocolNonRaise,
        UnparseableProtocol,
        ApiSchemaRaise,
        ApiSchemaUnchanged,
        ApiSchemaLowered,
        ApiSchemaUndeclared,
        ApiSchemaFirstDeclaration,
        UnparseableApiSchema,
    ];
}
