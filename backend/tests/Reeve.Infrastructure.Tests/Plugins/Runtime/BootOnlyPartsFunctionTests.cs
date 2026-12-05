using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Runtime;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

public sealed class BootOnlyPartsFunctionTests
{
    private const string V = "2.0.0";

    public static TheoryData<BootOnlyPartKinds, BootOnlyParts, BootOnlyPartKinds> Behind() => new()
    {
        { BootOnlyPartKinds.Triggers, BootOnlyParts.None, BootOnlyPartKinds.Triggers },
        { BootOnlyPartKinds.None, BootOnlyParts.None, BootOnlyPartKinds.None },
        { BootOnlyPartKinds.Registrations, BootOnlyParts.At(BootOnlyPartKinds.Registrations, V), BootOnlyPartKinds.None },
        { BootOnlyPartKinds.Triggers, BootOnlyParts.At(BootOnlyPartKinds.Triggers, "1.0.0"), BootOnlyPartKinds.Triggers },
        { BootOnlyPartKinds.None, BootOnlyParts.At(BootOnlyPartKinds.Triggers, "1.0.0"), BootOnlyPartKinds.Triggers },
        { BootOnlyPartKinds.None, BootOnlyParts.At(BootOnlyPartKinds.Triggers, null), BootOnlyPartKinds.Triggers },
        {
            BootOnlyPartKinds.WorkflowBlocks | BootOnlyPartKinds.Triggers,
            BootOnlyParts.At(BootOnlyPartKinds.Triggers, V), BootOnlyPartKinds.WorkflowBlocks
        },
    };

    [Theory]
    [MemberData(nameof(Behind))]
    public void A_kind_is_behind_when_the_version_declares_or_the_replica_loaded_it_and_its_loaded_version_differs(
        BootOnlyPartKinds declared, BootOnlyParts loaded, BootOnlyPartKinds behind)
    {
        loaded.BehindOf(declared, V).Should().Be(behind);
    }

    [Fact]
    public void A_kind_recorded_at_the_target_drops_out_and_the_kinds_still_behind_stay()
    {
        var declared = BootOnlyPartKinds.WorkflowBlocks | BootOnlyPartKinds.AlertSubscribers;
        var loaded = BootOnlyParts.At(declared, "1.0.0").With(BootOnlyPartKinds.WorkflowBlocks, V);

        loaded.BehindOf(declared, V).Should().Be(BootOnlyPartKinds.AlertSubscribers);
    }

    [Fact]
    public void Every_kind_recorded_at_the_target_leaves_nothing_behind()
    {
        var declared = BootOnlyPartKinds.WorkflowBlocks | BootOnlyPartKinds.AlertSubscribers;
        var loaded = BootOnlyParts.At(declared, "1.0.0")
            .With(BootOnlyPartKinds.WorkflowBlocks, V)
            .With(BootOnlyPartKinds.AlertSubscribers, V);

        loaded.BehindOf(declared, V).Should().Be(BootOnlyPartKinds.None);
    }

    [Fact]
    public void A_kind_the_target_dropped_stays_behind_after_the_others_reach_it()
    {
        var loaded = BootOnlyParts.At(BootOnlyPartKinds.WorkflowBlocks | BootOnlyPartKinds.AlertSubscribers, "1.0.0")
            .With(BootOnlyPartKinds.WorkflowBlocks, V);

        loaded.BehindOf(BootOnlyPartKinds.WorkflowBlocks, V).Should().Be(BootOnlyPartKinds.AlertSubscribers);
    }
}
