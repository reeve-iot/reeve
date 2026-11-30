using AwesomeAssertions;
using Reeve.Infrastructure.Tests.Workloads.Update;
using Reeve.Infrastructure.Workloads.Extension;
using Reeve.Infrastructure.Workloads.Update;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Domain;
using static Reeve.Workloads.DeploymentFixtures.DeploymentManifestBuilder;

namespace Reeve.Infrastructure.Tests.Workloads.Extension;

public sealed class ReeveWorkloadAxesParityTests
{
    private static readonly ProtocolDeploymentPermitContributor Contributor = new();

    private static WorkloadExtensions R(string version, string minSupported, string? apiSchema = null)
        => ReeveDeploymentScenarios.Reeve(version, minSupported, apiSchema);

    private sealed record Row(
        DeploymentManifest Previous,
        DeploymentManifest Candidate,
        string WorkloadId,
        ReeveWorkloadAxes Expected,
        DeploymentParkReasonKind[] ParkReasons)
    {
        public bool PreviousUnreadable { get; init; }
    }

    private static Row Same(WorkloadExtensions previous, WorkloadExtensions candidate, ReeveWorkloadAxes expected, params DeploymentParkReasonKind[] park)
        => new(Manifest(Workload("w", extensions: previous)), Manifest(Workload("w", extensions: candidate)), "w", expected, park);

    private static ReeveWorkloadAxes Axes(
        string? fromVersion, string? fromMin, string toVersion, string toMin, string? fromApi, string? toApi,
        bool floorRaised = false, bool protocolUnparseable = false, bool apiChanged = false, bool apiUnparseable = false)
        => new()
        {
            FromProtocolVersion = fromVersion,
            FromProtocolMinSupported = fromMin,
            ToProtocolVersion = toVersion,
            ToProtocolMinSupported = toMin,
            ProtocolFloorRaised = floorRaised,
            ProtocolUnparseable = protocolUnparseable,
            FromApiSchema = fromApi,
            ToApiSchema = toApi,
            ApiSchemaChanged = apiChanged,
            ApiSchemaUnparseable = apiUnparseable,
        };

    private static readonly IReadOnlyDictionary<string, Row> Rows = new Dictionary<string, Row>(StringComparer.Ordinal)
    {
        ["unchanged"] = Same(R("1", "1", "1"), R("1", "1", "1"), Axes("1", "1", "1", "1", "1", "1")),
        ["added"] = new(
            Manifest(Workload("a", extensions: R("1", "1"))),
            Manifest(Workload("a", extensions: R("1", "1")), Workload("b", extensions: R("2", "2", "3"))),
            "b",
            Axes(null, null, "2", "2", null, "3"),
            []),
        ["floor raised"] = Same(R("1", "1"), R("2", "2"), Axes("1", "1", "2", "2", null, null, floorRaised: true),
            DeploymentParkReasonKind.ProtocolFloorRaise),
        ["floor at the installed version"] = Same(R("1", "1"), R("2", "1"), Axes("1", "1", "2", "1", null, null)),
        ["floor below the installed version"] = Same(R("3", "2"), R("3", "2"), Axes("3", "2", "3", "2", null, null)),
        ["protocol zero"] = Same(R("0", "0"), R("1", "0"), Axes("0", "0", "1", "0", null, null)),
        ["candidate floor unparseable"] = Same(R("1", "1"), R("1", "abc"),
            Axes("1", "1", "1", "abc", null, null, protocolUnparseable: true), DeploymentParkReasonKind.UnparseableProtocol),
        ["candidate version unparseable"] = Same(R("1", "1"), R("x", "1"),
            Axes("1", "1", "x", "1", null, null, protocolUnparseable: true), DeploymentParkReasonKind.UnparseableProtocol),
        ["previous version blank"] = Same(R("", "1"), R("1", "1"),
            Axes("", "1", "1", "1", null, null, protocolUnparseable: true), DeploymentParkReasonKind.UnparseableProtocol),
        ["previous floor negative"] = Same(R("1", "-1"), R("1", "1"),
            Axes("1", "-1", "1", "1", null, null, protocolUnparseable: true), DeploymentParkReasonKind.UnparseableProtocol),
        ["pair changed"] = Same(R("1", "1", "1"), R("1", "1", "2"),
            Axes("1", "1", "1", "1", "1", "2", apiChanged: true), DeploymentParkReasonKind.ApiSchemaChange),
        ["pair lowered"] = Same(R("1", "1", "2"), R("1", "1", "1"),
            Axes("1", "1", "1", "1", "2", "1", apiChanged: true), DeploymentParkReasonKind.ApiSchemaChange),
        ["pair first declared"] = Same(R("1", "1"), R("1", "1", "1"), Axes("1", "1", "1", "1", null, "1")),
        ["pair withdrawn"] = Same(R("1", "1", "1"), R("1", "1"), Axes("1", "1", "1", "1", "1", null)),
        ["pair blank on the previous side"] = Same(R("1", "1", " "), R("1", "1", "1"), Axes("1", "1", "1", "1", " ", "1")),
        ["candidate pair unparseable"] = Same(R("1", "1", "1"), R("1", "1", "x"),
            Axes("1", "1", "1", "1", "1", "x", apiUnparseable: true), DeploymentParkReasonKind.UnparseableApiSchema),
        ["candidate pair unparseable, previous undeclared"] = Same(R("1", "1"), R("1", "1", "x"),
            Axes("1", "1", "1", "1", null, "x", apiUnparseable: true), DeploymentParkReasonKind.UnparseableApiSchema),
        ["previous pair unparseable"] = Same(R("1", "1", "x"), R("1", "1", "1"),
            Axes("1", "1", "1", "1", "x", "1", apiUnparseable: true), DeploymentParkReasonKind.UnparseableApiSchema),
        ["unreadable previous"] = Same(R("2", "2", "2"), R("2", "2", "2"),
            Axes("", "", "2", "2", null, "2", protocolUnparseable: true), DeploymentParkReasonKind.UnparseableProtocol)
            with { PreviousUnreadable = true },
    };

    public static TheoryData<string> Names()
    {
        var data = new TheoryData<string>();
        foreach (var name in Rows.Keys)
        {
            data.Add(name);
        }

        return data;
    }

    private static WorkloadDiff DiffOf(Row row)
        => DiffOf(row.Previous, row.Candidate, row.PreviousUnreadable).Workloads.Single(w => w.WorkloadId == row.WorkloadId);

    private static WorkloadDeploymentDiff DiffOf(
        DeploymentManifest previous, DeploymentManifest candidate, bool previousUnreadable = false)
        => WorkloadDeploymentDiff.Compute(
            previous, ReeveDeploymentScenario.RequirementsOf(previous), ReeveDeploymentScenario.NoResolvedParameters,
            candidate, ReeveDeploymentScenario.RequirementsOf(candidate), previousUnreadable);

    [Theory]
    [MemberData(nameof(Names))]
    public void Reeve_computes_the_axes_the_reference_computes(string name)
    {
        var row = Rows[name];
        var diff = DiffOf(row);

        var reeve = ReeveWorkloadAxes.Compute(diff);

        reeve.Should().Be(row.Expected, "the recorded row");
    }

    [Fact]
    public void An_unreadable_previous_side_reads_as_undeclared_whatever_it_carries()
    {
        var axes = ReeveWorkloadAxes.Compute(
            isAdded: false, R("2", "2", "2"), R("2", "2", "2"), previousUnreadable: true);

        axes.Should().Be(Rows["unreadable previous"].Expected);
    }

    [Fact]
    public void An_added_workload_stays_vacuous_even_when_the_previous_side_is_unreadable()
    {
        var axes = ReeveWorkloadAxes.Compute(isAdded: true, null, R("2", "2", "3"), previousUnreadable: true);

        axes.Should().Be(Rows["added"].Expected);
    }

    [Fact]
    public void The_same_diff_with_a_readable_previous_side_is_judged_on_its_tokens()
    {
        var axes = ReeveWorkloadAxes.Compute(
            isAdded: false, R("2", "2", "2"), R("2", "2", "2"), previousUnreadable: false);

        axes.Should().Be(Axes("2", "2", "2", "2", "2", "2"));
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void Each_roll_up_flag_is_raised_by_exactly_the_rows_that_raise_it_on_their_workload(string name)
    {
        var row = Rows[name];
        var axes = ReeveWorkloadAxes.Compute(DiffOf(row));
        var clean = ReeveWorkloadAxes.Compute(DiffOf(Rows["unchanged"]));

        var rollup = ReeveUpdateAxesRollup.Of([clean, clean, axes]);

        rollup.Should().Be(new ReeveUpdateAxesRollup
        {
            AnyProtocolFloorRaised = row.Expected.ProtocolFloorRaised,
            AnyProtocolUnparseable = row.Expected.ProtocolUnparseable,
            AnyApiSchemaChanged = row.Expected.ApiSchemaChanged,
            AnyApiSchemaUnparseable = row.Expected.ApiSchemaUnparseable,
        });
        rollup.RequiresApprove(anySecurityEscalation: false, anyAddedWorkloadRequiresApproval: false)
            .Should().Be(row.ParkReasons.Length > 0, "an update asks a human exactly when a Reeve axis parks it");
    }

    [Fact]
    public void An_update_with_no_workloads_raises_nothing()
    {
        var rollup = ReeveUpdateAxesRollup.Of([]);

        rollup.Should().Be(new ReeveUpdateAxesRollup());
        rollup.RequiresApprove(false, false).Should().BeFalse();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void A_security_escalation_or_a_privileged_added_workload_asks_even_on_clean_axes(bool escalation, bool addedApproval)
    {
        var clean = ReeveWorkloadAxes.Compute(DiffOf(Rows["unchanged"]));

        ReeveUpdateAxesRollup.Of([clean]).RequiresApprove(escalation, addedApproval).Should().BeTrue();
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void The_permit_carries_the_axes_and_parks_on_exactly_their_reasons(string name)
    {
        var row = Rows[name];
        var diff = DiffOf(row.Previous, row.Candidate, row.PreviousUnreadable);

        var facts = DeploymentPermitFacts.FromDiff(diff);
        var decision = DeploymentPermitEvaluator.EvaluateWith(Contributor, facts, row.Candidate);

        facts.Workloads.Single(w => w.WorkloadId == row.WorkloadId).Should().BeEquivalentTo(row.Expected);
        decision.ParkReasons.Select(r => r.Kind).Should().BeEquivalentTo(row.ParkReasons);
        decision.Outcome.Should().Be(row.ParkReasons.Length > 0 ? DeploymentPermitOutcome.Park : DeploymentPermitOutcome.AutoApprove);
    }

    [Fact]
    public void An_unreadable_previous_side_fails_closed_through_the_permit_and_the_review()
    {
        var row = Rows["unreadable previous"];
        var diff = DiffOf(row.Previous, row.Candidate, row.PreviousUnreadable);

        var decision = DeploymentPermitEvaluator.EvaluateWith(Contributor, DeploymentPermitFacts.FromDiff(diff), row.Candidate);
        var rollup = ReeveUpdateAxesRollup.Of(diff.Workloads.Select(ReeveWorkloadAxes.Compute));

        decision.Outcome.Should().Be(DeploymentPermitOutcome.Park);
        rollup.RequiresApprove(anySecurityEscalation: false, anyAddedWorkloadRequiresApproval: false).Should().BeTrue();
    }

    [Fact]
    public void The_permit_reads_every_workload_of_a_diff()
    {
        var previous = Manifest(
            Workload("a", extensions: R("1", "1")), Workload("b", extensions: R("1", "1")), Workload("c", extensions: R("1", "1")));
        var candidate = Manifest(
            Workload("a", extensions: R("1", "1")), Workload("b", extensions: R("1", "1")), Workload("c", extensions: R("2", "2")));

        var facts = DeploymentPermitFacts.FromDiff(DiffOf(previous, candidate));

        facts.Workloads.Select(w => (w.WorkloadId, w.ProtocolFloorRaised)).Should().Equal(("a", false), ("b", false), ("c", true));
    }
}
