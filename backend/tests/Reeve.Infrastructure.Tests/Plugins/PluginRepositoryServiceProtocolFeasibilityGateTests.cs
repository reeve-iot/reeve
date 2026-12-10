using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.DeploymentFixtures;
using static Reeve.Workloads.DeploymentFixtures.DeploymentManifestBuilder;
using Xunit;
using Scenarios = Reeve.Infrastructure.Tests.Workloads.Update.ReeveDeploymentScenarios;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRepositoryServiceProtocolFeasibilityGateTests
{
    private const string InstalledVersion = "2.15.5";
    private const string CandidateVersion = "2.18.0";

    private static string? Evaluate(DeploymentManifest? previous, DeploymentManifest? candidate)
        => WorkloadDeploymentConsent.EvaluateDeploymentFeasibilityRefusal(
            previous, candidate, InstalledVersion, CandidateVersion);

    [Fact]
    public void A_candidate_raising_the_protocol_floor_is_refused()
    {
        var scenario = Scenarios.ProtocolFloorRaise;

        var refusal = Evaluate(scenario.Previous, scenario.Candidate);

        refusal.Should().NotBeNullOrWhiteSpace(
            "the raise is computable from the two manifests, so it must be decided before anything is applied");
    }

    [Fact]
    public void The_refusal_names_both_versions_both_protocol_declarations_and_the_way_out()
    {
        var scenario = Scenarios.ProtocolFloorRaise;

        var refusal = Evaluate(scenario.Previous, scenario.Candidate)!;

        refusal.Should().Contain(InstalledVersion).And.Contain(CandidateVersion);
        refusal.Should().Contain("version 1, minSupported 1", "the installed declaration");
        refusal.Should().Contain("version 2, minSupported 2", "the candidate declaration");
        refusal.Should().Contain("protocol.version").And.Contain("protocol.minSupported",
            "the operator must be told which of the two knobs is the problem");
        refusal.Should().Contain("backend");
    }

    [Fact]
    public void A_new_dialect_that_keeps_the_old_floor_is_not_refused()
    {
        var scenario = Scenarios.ProtocolNonRaise;

        Evaluate(scenario.Previous, scenario.Candidate).Should().BeNull(
            "raising protocol.version while keeping minSupported is exactly the supported way to ship a new dialect");
    }

    [Fact]
    public void A_security_escalation_is_not_refused_here()
    {
        var previous = Manifest(Workload(extensions: Scenarios.Reeve("1", "1")));
        var candidate = Manifest(Workload(
            privileges: new WorkloadPrivileges { Privileged = true }, extensions: Scenarios.Reeve("1", "1")));

        Evaluate(previous, candidate).Should().BeNull(
            "a privilege escalation is a CONSENT question the operator answered on the consent panel; the "
            + "workloads.approve + acknowledgement gate is what enforces it, not this one");
    }

    [Fact]
    public void An_unchanged_deployment_is_not_refused()
    {
        var manifest = Manifest(Workload(extensions: Scenarios.Reeve("1", "1")));

        Evaluate(manifest, manifest).Should().BeNull();
    }

    [Fact]
    public void An_unknown_previous_manifest_does_not_refuse()
    {
        Evaluate(null, Scenarios.ProtocolFloorRaise.Candidate).Should().BeNull();
    }

    [Fact]
    public void A_plugin_with_no_deployment_section_is_not_refused()
    {
        Evaluate(null, null).Should().BeNull("a non-deployment plugin has no sidecar and no protocol at all");
    }

    [Fact]
    public void A_workload_added_by_the_candidate_is_not_refused_for_having_no_previous_protocol()
    {
        var previous = Manifest(Workload(id: "a", extensions: Scenarios.Reeve("1", "1")));
        var candidate = Manifest(Workload(id: "a", extensions: Scenarios.Reeve("1", "1")), Workload(id: "b", extensions: Scenarios.Reeve("2", "2")));

        Evaluate(previous, candidate).Should().BeNull();
    }
}
