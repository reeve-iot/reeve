using AwesomeAssertions;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Workloads.Update;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Update;
namespace Reeve.Infrastructure.Tests.Workloads.Update;

public sealed class ProtocolDeploymentPermitContributorTests
{
    private static WorkloadManifest Workload(
        string id = "w",
        WorkloadPrivileges? privileges = null,
        string protocolVersion = "1",
        string protocolMinSupported = "1",
        string? apiSchema = null,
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
            Extensions = ReeveDeploymentScenarios.Reeve(protocolVersion, protocolMinSupported, apiSchema),
            Parameters = parameters ?? Array.Empty<WorkloadParameter>(),
        };

    private static DeploymentManifest Manifest(params WorkloadManifest[] workloads)
        => new() { SchemaVersion = 1, Workloads = workloads };

    private static DeploymentPermitFacts FactsOf(DeploymentManifest prev, DeploymentManifest cand)
        => ReeveDeploymentScenario.Simple("c", "c", prev, cand, DeploymentPermitOutcome.AutoApprove).Facts();

    private static readonly ProtocolDeploymentPermitContributor Contributor = new();

    private static DeploymentPermitDecision Evaluate(DeploymentManifest prev, DeploymentManifest cand)
        => DeploymentPermitEvaluator.EvaluateWith(Contributor, FactsOf(prev, cand), cand);

    [Fact]
    public void Protocol_floor_raise_is_a_feasibility_block()
    {
        var decision = Evaluate(
            Manifest(Workload(protocolVersion: "1", protocolMinSupported: "1")),
            Manifest(Workload(protocolVersion: "2", protocolMinSupported: "2")));

        decision.Outcome.Should().Be(DeploymentPermitOutcome.Park);
        decision.IsInfeasible.Should().BeTrue("a floor raise is a fact about the two manifests, not a consent question");
        decision.FeasibilityReasons.Should().ContainSingle()
            .Which.Kind.Should().Be(DeploymentParkReasonKind.ProtocolFloorRaise);
        decision.ConsentReasons.Should().BeEmpty();
        decision.ParkReasons.Single().Detail.Should().Contain("minSupported 2",
            "the park reason names the declaration that raised the floor, not just the fact that one did");
    }

    [Fact]
    public void Pair_contract_change_parks_for_consent_and_does_not_refuse_an_operator()
    {
        var decision = Evaluate(
            Manifest(Workload(apiSchema: "1")),
            Manifest(Workload(apiSchema: "2")));

        decision.Outcome.Should().Be(DeploymentPermitOutcome.Park);
        decision.IsInfeasible.Should().BeFalse(
            "the rollout CAN succeed — refusing it would make a payload re-encoding permanently uninstallable");
        decision.ConsentReasons.Should().ContainSingle()
            .Which.Kind.Should().Be(DeploymentParkReasonKind.ApiSchemaChange);
        decision.FeasibilityReasons.Should().BeEmpty();
    }

    [Fact]
    public void Adopting_the_pair_axis_for_the_first_time_auto_applies()
    {
        var decision = Evaluate(
            Manifest(Workload(apiSchema: null)),
            Manifest(Workload(apiSchema: "2")));

        decision.Outcome.Should().Be(DeploymentPermitOutcome.AutoApprove);
        decision.IsInfeasible.Should().BeFalse();
        decision.ParkReasons.Should().BeEmpty();
        decision.InformationalNotes.Should().ContainSingle().Which.Should().Contain("apiSchema 2",
            "the operator should still SEE that the release started declaring a pair contract");
    }

    [Fact]
    public void Unparseable_protocol_parks_but_does_not_refuse_an_operator()
    {
        var decision = Evaluate(
            Manifest(Workload(protocolVersion: "1", protocolMinSupported: "1")),
            Manifest(Workload(protocolVersion: "1.2", protocolMinSupported: "1")));

        decision.Outcome.Should().Be(DeploymentPermitOutcome.Park);
        decision.ParkReasons.Should().Contain(r => r.Kind == DeploymentParkReasonKind.UnparseableProtocol);
        decision.IsInfeasible.Should().BeFalse();
    }

    [Fact]
    public void A_clean_diff_is_neither_infeasible_nor_blocked()
    {
        var decision = Evaluate(
            Manifest(Workload(protocolVersion: "1")),
            Manifest(Workload(protocolVersion: "2", protocolMinSupported: "1")));

        decision.Outcome.Should().Be(DeploymentPermitOutcome.AutoApprove);
        decision.IsInfeasible.Should().BeFalse();
        decision.FeasibilityReasons.Should().BeEmpty();
    }

    [Fact]
    public void The_refusal_message_carries_both_versions_both_protocol_declarations_and_what_to_do()
    {
        var previous = Manifest(Workload(id: "matter-adapter", protocolVersion: "1", protocolMinSupported: "1"));
        var candidate = Manifest(Workload(id: "matter-adapter", protocolVersion: "2", protocolMinSupported: "2"));
        var facts = FactsOf(previous, candidate);
        var decision = DeploymentPermitEvaluator.EvaluateWith(Contributor, facts, candidate);

        var message = Contributor.DescribeRefusal(
            decision, facts, installedVersion: "2.15.5", candidateVersion: "2.18.0");

        message.Should().NotBeNull();
        message.Should().Contain("2.15.5").And.Contain("2.18.0", "the operator must see WHICH update was refused");
        message.Should().Contain("matter-adapter", "the workload that carries the raise is named");
        message.Should().Contain("version 1, minSupported 1");
        message.Should().Contain("version 2, minSupported 2");
        message.Should().Contain("protocol.version");
        message.Should().Contain("protocol.minSupported");
        message.Should().Contain("backend");
    }

    [Fact]
    public void There_is_no_refusal_message_without_a_feasibility_reason()
    {
        var previous = Manifest(Workload());
        var candidate = Manifest(Workload(privileges: new WorkloadPrivileges { Privileged = true }));
        var facts = FactsOf(previous, candidate);

        Contributor.DescribeRefusal(
            DeploymentPermitEvaluator.EvaluateWith(Contributor, facts, candidate), facts, installedVersion: "2.15.5", candidateVersion: "2.18.0")
            .Should().BeNull("a consent-axis park is not a refusal");
    }
}
