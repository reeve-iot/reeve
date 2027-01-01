using System;
using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Plugins;
using Reeve.Workloads.Abstractions.Domain;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginCandidateConsentTests
{
    private static readonly IReadOnlyCollection<string> Deploys = [PluginPermissions.WorkloadsDeploy];
    private static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> NoNames =
        new Dictionary<string, IReadOnlyList<string>>();

    private static WorkloadPrivilegeRequirements Service() => new() { Kind = WorkloadKind.Service };

    private static WorkloadPrivilegeRequirements Operator() => Service() with { NetworkMode = WorkloadNetworkMode.OperatorNetwork };

    private static Dictionary<string, WorkloadPrivilegeRequirements> Required(
        params (string Id, WorkloadPrivilegeRequirements Requirements)[] entries) =>
        entries.ToDictionary(entry => entry.Id, entry => entry.Requirements, StringComparer.Ordinal);

    private static ConsentedDeploymentProfile Recorded(
        params (string Id, WorkloadPrivilegeRequirements Requirements)[] entries) => new(Required(entries));

    private static Dictionary<string, IReadOnlyList<string>> Names(string id, string name) =>
        new(StringComparer.Ordinal) { [id] = [name] };

    [Fact]
    public void An_operator_update_records_what_consent_does_not_cover_and_keeps_what_it_does()
    {
        var after = PluginCandidateConsent.AfterCommit(
            Recorded(("covered", Service() with { Privileged = true }), ("narrower", Service())), Deploys,
            Required(("covered", Service()), ("narrower", Service() with { Privileged = true }), ("added", Service())),
            NoNames, onlyMissing: false)!;

        after.Workloads["covered"].Privileged.Should().BeTrue();
        after.Workloads["narrower"].Privileged.Should().BeTrue("the operator approved the update for what it needs");
        after.Workloads.Should().ContainKey("added");
    }

    [Fact]
    public void An_unattended_update_records_only_workloads_with_no_entry()
    {
        var after = PluginCandidateConsent.AfterCommit(
            Recorded(("suspended", Service())), Deploys,
            Required(("suspended", Service() with { Privileged = true }), ("added", Service())), NoNames, onlyMissing: true)!;

        after.Workloads["suspended"].Privileged.Should().BeFalse("widening it would lift a hold nobody approved");
        after.Workloads.Should().ContainKey("added");
    }

    [Fact]
    public void A_candidate_that_does_not_permit_deployment_records_nothing()
    {
        var recorded = Recorded(("controller", Service()));

        PluginCandidateConsent.AfterCommit(recorded, [], Required(("added", Service())), NoNames, onlyMissing: false)
            .Should().BeSameAs(recorded);
    }

    [Fact]
    public void The_operator_networks_follow_the_update_the_operator_consented_to()
    {
        var onNetwork = PluginCandidateConsent.AfterCommit(
            Recorded(("controller", Operator())), Deploys, Required(("controller", Operator())),
            Names("controller", "lan-a"), onlyMissing: false)!;
        var kept = PluginCandidateConsent.AfterCommit(
            onNetwork, Deploys, Required(("controller", Operator())), NoNames, onlyMissing: false)!;
        var dropped = PluginCandidateConsent.AfterCommit(
            onNetwork, Deploys, Required(("controller", Service())), Names("controller", "lan-a"), onlyMissing: false)!;

        onNetwork.AttachmentNames["controller"].Should().Equal("lan-a");
        kept.AttachmentNames["controller"].Should().Equal("lan-a");
        dropped.AttachmentNames.Should().NotContainKey("controller");
    }
}
