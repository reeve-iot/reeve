using AwesomeAssertions;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Domain;
using Reeve.Infrastructure.Workloads.Update;

namespace Reeve.Infrastructure.Tests.Workloads.Update;

public sealed class DeploymentPermitAxisTests
{
    private static WorkloadManifest Workload(
        string id = "w",
        WorkloadPrivileges? privileges = null,
        IReadOnlyList<WorkloadParameter>? parameters = null)
        => new()
        {
            Id = id,
            DisplayName = id.ToUpperInvariant(),
            Image = new WorkloadImage { Ref = "reg/img", Digest = "sha256:" + new string('a', 64) },
            Kind = WorkloadKind.SingleNode,
            Privileges = privileges,
            Volumes = Array.Empty<WorkloadVolume>(),
            Health = new WorkloadHealth { Mode = WorkloadHealthMode.Container },
            Parameters = parameters ?? Array.Empty<WorkloadParameter>(),
        };

    private static DeploymentManifest Manifest(params WorkloadManifest[] workloads)
        => new() { SchemaVersion = 1, Workloads = workloads };

    private static WorkloadDeploymentDiff DiffOf(DeploymentManifest prev, DeploymentManifest cand)
        => WorkloadDeploymentDiff.Compute(
            prev,
            prev.Workloads.ToDictionary(
                w => w.Id, w => WorkloadPrivilegeRequirements.FromWorkload(w, new Dictionary<string, string>()), StringComparer.Ordinal),
            new Dictionary<string, IReadOnlyDictionary<string, string?>>(StringComparer.Ordinal),
            cand,
            cand.Workloads.ToDictionary(
                w => w.Id, w => WorkloadPrivilegeRequirements.FromWorkload(w, new Dictionary<string, string>()), StringComparer.Ordinal));

    private static DeploymentPermitDecision Evaluate(DeploymentManifest prev, DeploymentManifest cand)
        => DeploymentPermitEvaluator.Evaluate(
            DeploymentPermitFacts.FromDiff(DiffOf(prev, cand)), cand, DeploymentPermitContribution.None);

    private static readonly IReadOnlyDictionary<DeploymentParkReasonKind, DeploymentPermitAxis> Expected =
        new Dictionary<DeploymentParkReasonKind, DeploymentPermitAxis>
        {
            [DeploymentParkReasonKind.SecurityEscalation] = DeploymentPermitAxis.Consent,
            [DeploymentParkReasonKind.ProtocolFloorRaise] = DeploymentPermitAxis.Feasibility,
            [DeploymentParkReasonKind.UnparseableProtocol] = DeploymentPermitAxis.Consent,
            [DeploymentParkReasonKind.NewRequiredParameters] = DeploymentPermitAxis.Consent,
            [DeploymentParkReasonKind.WorkloadAdded] = DeploymentPermitAxis.Consent,
            [DeploymentParkReasonKind.ApiSchemaChange] = DeploymentPermitAxis.Consent,
            [DeploymentParkReasonKind.UnparseableApiSchema] = DeploymentPermitAxis.Consent,
        };

    [Fact]
    public void Every_park_reason_kind_declares_an_axis()
    {
        var kinds = Enum.GetValues<DeploymentParkReasonKind>();

        kinds.Should().NotBeEmpty().And.OnlyContain(k => Expected.ContainsKey(k),
            "every park reason kind must have its axis decided explicitly — a new kind defaulting to Consent is how "
            + "the protocol floor became waivable by an operator click");

        foreach (var kind in kinds)
        {
            kind.Axis().Should().Be(Expected[kind], "the axis of {0} is fixed by the table above", kind);
        }
    }

    [Fact]
    public void Security_escalation_is_a_consent_block_only()
    {
        var decision = Evaluate(
            Manifest(Workload()),
            Manifest(Workload(privileges: new WorkloadPrivileges { Privileged = true })));

        decision.Outcome.Should().Be(DeploymentPermitOutcome.Park);
        decision.IsInfeasible.Should().BeFalse("an operator who saw the consent panel may legitimately approve this");
        decision.ConsentReasons.Should().ContainSingle()
            .Which.Kind.Should().Be(DeploymentParkReasonKind.SecurityEscalation);
        decision.FeasibilityReasons.Should().BeEmpty();
    }

}
