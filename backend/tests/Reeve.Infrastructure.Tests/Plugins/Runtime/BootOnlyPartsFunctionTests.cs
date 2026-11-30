using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Runtime;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

public sealed class BootOnlyPartsFunctionTests
{
    private const string V = "2.0.0";

    public static TheoryData<BootOnlyPartKinds, BootOnlyParts?, bool, BootOnlyPartKinds> Verdicts() => new()
    {
        { BootOnlyPartKinds.Triggers, null, true, BootOnlyPartKinds.Triggers },
        { BootOnlyPartKinds.None, null, false, BootOnlyPartKinds.None },
        { BootOnlyPartKinds.Registrations, BootOnlyParts.At(BootOnlyPartKinds.Registrations, V), false, BootOnlyPartKinds.None },
        { BootOnlyPartKinds.Triggers, BootOnlyParts.At(BootOnlyPartKinds.Triggers, "1.0.0"), true, BootOnlyPartKinds.Triggers },
        { BootOnlyPartKinds.None, BootOnlyParts.At(BootOnlyPartKinds.Triggers, "1.0.0"), true, BootOnlyPartKinds.None },
        { BootOnlyPartKinds.None, BootOnlyParts.At(BootOnlyPartKinds.Triggers, null), true, BootOnlyPartKinds.None },
        {
            BootOnlyPartKinds.WorkflowBlocks | BootOnlyPartKinds.Triggers,
            BootOnlyParts.At(BootOnlyPartKinds.Triggers, V), true, BootOnlyPartKinds.WorkflowBlocks
        },
    };

    [Theory]
    [MemberData(nameof(Verdicts))]
    public void A_kind_is_pending_when_the_version_declares_or_the_replica_loaded_it_and_its_loaded_version_differs(
        BootOnlyPartKinds declared, BootOnlyParts? loaded, bool pending, BootOnlyPartKinds named)
    {
        BootOnlyPartsFunction.Decide(declared, loaded, V).Should().Be(new BootOnlyPartsVerdict(pending, named));
    }

    [Fact]
    public void A_kind_recorded_at_the_target_drops_out_and_the_kinds_still_behind_stay_named()
    {
        var declared = BootOnlyPartKinds.WorkflowBlocks | BootOnlyPartKinds.AlertSubscribers;
        var loaded = BootOnlyParts.At(declared, "1.0.0").With(BootOnlyPartKinds.WorkflowBlocks, V);

        BootOnlyPartsFunction.Decide(declared, loaded, V)
            .Should().Be(new BootOnlyPartsVerdict(true, BootOnlyPartKinds.AlertSubscribers));
    }

    [Fact]
    public void Every_kind_recorded_at_the_target_leaves_nothing_pending()
    {
        var declared = BootOnlyPartKinds.WorkflowBlocks | BootOnlyPartKinds.AlertSubscribers;
        var loaded = BootOnlyParts.At(declared, "1.0.0")
            .With(BootOnlyPartKinds.WorkflowBlocks, V)
            .With(BootOnlyPartKinds.AlertSubscribers, V);

        BootOnlyPartsFunction.Decide(declared, loaded, V).Should().Be(new BootOnlyPartsVerdict(false, BootOnlyPartKinds.None));
    }

    [Fact]
    public void A_kind_the_target_dropped_keeps_the_verdict_pending_after_the_others_reach_it()
    {
        var loaded = BootOnlyParts.At(BootOnlyPartKinds.WorkflowBlocks | BootOnlyPartKinds.AlertSubscribers, "1.0.0")
            .With(BootOnlyPartKinds.WorkflowBlocks, V);

        BootOnlyPartsFunction.Decide(BootOnlyPartKinds.WorkflowBlocks, loaded, V)
            .Should().Be(new BootOnlyPartsVerdict(true, BootOnlyPartKinds.None));
    }
}
