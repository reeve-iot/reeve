using AwesomeAssertions;
using Reeve.Domain.Workloads;
using static Reeve.Infrastructure.Tests.Workloads.Update.ReeveDeploymentScenarios;
using Reeve.Infrastructure.Workloads.Update;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Infrastructure.Workloads.Extension;
using Reeve.Workloads.DeploymentFixtures;
using Reeve.PluginDeployment;
namespace Reeve.Infrastructure.Tests.Workloads.Update;

public sealed class ReeveWorkloadAxesTests
{
    private static readonly ProtocolDeploymentPermitContributor Contributor = new();

    public static TheoryData<string> Scenarios()
    {
        var data = new TheoryData<string>();
        foreach (var scenario in All)
        {
            data.Add(scenario.Name);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Scenarios))]
    public void Every_host_scenario_matches_the_contributor(string scenarioName)
    {
        var scenario = All.Single(s => s.Name == scenarioName);

        var mismatches = scenario.Mismatches(scenario.Evaluate(Contributor));

        mismatches.Should().BeEmpty(
            "the host fixture '{0}' must match the contributor production runs", scenarioName);
    }

    [Fact]
    public void The_host_corpus_covers_every_kind_the_library_corpus_gave_up()
    {
        var covered = All.SelectMany(s => s.ExpectedParkReasonKinds).Distinct().ToList();

        covered.Should().Contain(
        [
            DeploymentParkReasonKind.ProtocolFloorRaise,
            DeploymentParkReasonKind.UnparseableProtocol,
            DeploymentParkReasonKind.ApiSchemaChange,
            DeploymentParkReasonKind.UnparseableApiSchema,
        ]);
    }

    [Fact]
    public void A_pair_contract_raise_parks_on_its_own_axis_with_the_session_envelope_untouched()
    {
        var decision = ApiSchemaRaise.Evaluate(Contributor);

        decision.Outcome.Should().Be(DeploymentPermitOutcome.Park);
        var reason = decision.ParkReasons
            .Should().ContainSingle(r => r.Kind == DeploymentParkReasonKind.ApiSchemaChange).Subject;
        reason.Fields.Should().Contain("[w] pair contract 1 → 2");
        decision.ParkReasons.Should().NotContain(
            r => r.Kind == DeploymentParkReasonKind.ProtocolFloorRaise,
            "the session envelope never moved — parking on the envelope axis would conflate the two axes");
    }

    [Fact]
    public void An_undeclared_pair_contract_leaves_the_axis_inert()
    {
        ReeveWorkloadExtension.Read(ApiSchemaUndeclared.Previous.Workloads[0].Extensions).ApiSchema.Should().BeNull();
        ReeveWorkloadExtension.Read(ApiSchemaUndeclared.Candidate.Workloads[0].Extensions).ApiSchema.Should().BeNull();

        var decision = ApiSchemaUndeclared.Evaluate(Contributor);

        decision.Outcome.Should().Be(DeploymentPermitOutcome.AutoApprove);
        decision.ParkReasons.Should().BeEmpty();
    }

    private static ReeveWorkloadAxes AxesOf(string previous, string candidate)
    {
        var diff = ReeveDeploymentScenario.Simple(
            "axes", "axes",
            DeploymentManifestBuilder.Manifest(DeploymentManifestBuilder.Workload(extensions: DeploymentManifestBuilder.Extensions(previous))),
            DeploymentManifestBuilder.Manifest(DeploymentManifestBuilder.Workload(extensions: DeploymentManifestBuilder.Extensions(candidate))),
            DeploymentPermitOutcome.AutoApprove).Diff();

        return ReeveWorkloadAxes.Compute(diff.Workloads[0]);
    }

    private static string Envelope(string version, string minSupported)
        => "{\"reeve\":{\"protocol\":{\"version\":\"" + version + "\",\"minSupported\":\"" + minSupported + "\"}}}";

    [Fact]
    public void Protocol_floor_raise_is_flagged()
    {
        var axes = AxesOf(Envelope("1", "1"), Envelope("2", "2"));

        axes.ProtocolFloorRaised.Should().BeTrue();
        axes.ProtocolUnparseable.Should().BeFalse();
        axes.FromProtocolVersion.Should().Be("1");
        axes.ToProtocolMinSupported.Should().Be("2");
    }

    [Theory]
    [InlineData("1", "1", "2", "1")]
    [InlineData("3", "2", "3", "2")]
    public void Protocol_floor_not_above_installed_version_is_not_a_raise(
        string previousVersion, string previousMin, string candidateVersion, string candidateMin)
    {
        AxesOf(Envelope(previousVersion, previousMin), Envelope(candidateVersion, candidateMin))
            .ProtocolFloorRaised.Should().BeFalse();
    }

    [Fact]
    public void Unparseable_candidate_protocol_min_is_flagged_fail_closed()
    {
        var axes = AxesOf(Envelope("1", "1"), Envelope("1", "abc"));

        axes.ProtocolUnparseable.Should().BeTrue();
        axes.ProtocolFloorRaised.Should().BeFalse();
    }

    [Fact]
    public void Unparseable_previous_version_is_flagged_fail_closed()
    {
        AxesOf(Envelope("", "1"), Envelope("1", "1")).ProtocolUnparseable.Should().BeTrue();
    }

    [Fact]
    public void A_workload_declaring_no_reeve_namespace_fails_closed()
    {
        AxesOf("""{"acme":{"tier":"gold"}}""", """{"acme":{"tier":"gold"}}""")
            .ProtocolUnparseable.Should().BeTrue();
    }

    [Fact]
    public void The_axes_read_an_empty_extension_map_on_the_previous_side_as_undeclared()
    {
        var axes = AxesOf("{}", """{"reeve":{"protocol":{"version":"2","minSupported":"2"}}}""");

        axes.ProtocolUnparseable.Should().BeTrue();
        axes.ProtocolFloorRaised.Should().BeFalse("an unparseable pair never also claims a floor raise");
    }

    [Fact]
    public void The_refusal_prose_names_the_peer_the_library_cannot_know()
    {
        var decision = ProtocolFloorRaise.Evaluate(Contributor);

        var prose = Contributor.DescribeRefusal(decision, ProtocolFloorRaise.Facts(), "2.15.5", "2.18.0");

        prose.Should().NotBeNullOrWhiteSpace();
        prose.Should().Contain("minSupported");
    }

}
