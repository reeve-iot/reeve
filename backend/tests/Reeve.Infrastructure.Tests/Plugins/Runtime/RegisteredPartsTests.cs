using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Runtime;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

public sealed class RegisteredPartsTests
{
    private const string V = "2.0.0";

    public static TheoryData<PluginPartKinds, RegisteredParts, PluginPartKinds> Behind() => new()
    {
        { PluginPartKinds.Triggers, RegisteredParts.None, PluginPartKinds.Triggers },
        { PluginPartKinds.None, RegisteredParts.None, PluginPartKinds.None },
        { PluginPartKinds.Registrations, RegisteredParts.At(PluginPartKinds.Registrations, V), PluginPartKinds.None },
        { PluginPartKinds.Triggers, RegisteredParts.At(PluginPartKinds.Triggers, "1.0.0"), PluginPartKinds.Triggers },
        { PluginPartKinds.None, RegisteredParts.At(PluginPartKinds.Triggers, "1.0.0"), PluginPartKinds.Triggers },
        { PluginPartKinds.None, RegisteredParts.At(PluginPartKinds.Triggers, null), PluginPartKinds.Triggers },
        {
            PluginPartKinds.WorkflowBlocks | PluginPartKinds.Triggers,
            RegisteredParts.At(PluginPartKinds.Triggers, V), PluginPartKinds.WorkflowBlocks
        },
    };

    [Theory]
    [MemberData(nameof(Behind))]
    public void A_kind_is_behind_when_the_version_declares_or_the_replica_loaded_it_and_its_loaded_version_differs(
        PluginPartKinds declared, RegisteredParts loaded, PluginPartKinds behind)
    {
        loaded.BehindOf(declared, V).Should().Be(behind);
    }

    [Fact]
    public void A_kind_recorded_at_the_target_drops_out_and_the_kinds_still_behind_stay()
    {
        var declared = PluginPartKinds.WorkflowBlocks | PluginPartKinds.AlertSubscribers;
        var loaded = RegisteredParts.At(declared, "1.0.0").With(PluginPartKinds.WorkflowBlocks, V);

        loaded.BehindOf(declared, V).Should().Be(PluginPartKinds.AlertSubscribers);
    }

    [Fact]
    public void Every_kind_recorded_at_the_target_leaves_nothing_behind()
    {
        var declared = PluginPartKinds.WorkflowBlocks | PluginPartKinds.AlertSubscribers;
        var loaded = RegisteredParts.At(declared, "1.0.0")
            .With(PluginPartKinds.WorkflowBlocks, V)
            .With(PluginPartKinds.AlertSubscribers, V);

        loaded.BehindOf(declared, V).Should().Be(PluginPartKinds.None);
    }

    [Fact]
    public void A_kind_the_target_dropped_stays_behind_after_the_others_reach_it()
    {
        var loaded = RegisteredParts.At(PluginPartKinds.WorkflowBlocks | PluginPartKinds.AlertSubscribers, "1.0.0")
            .With(PluginPartKinds.WorkflowBlocks, V);

        loaded.BehindOf(PluginPartKinds.WorkflowBlocks, V).Should().Be(PluginPartKinds.AlertSubscribers);
    }
}
