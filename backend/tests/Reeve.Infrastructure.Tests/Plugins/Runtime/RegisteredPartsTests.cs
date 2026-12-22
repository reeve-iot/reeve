using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Runtime;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

public sealed class RegisteredPartsTests
{
    private const string V = "2.0.0";

    public static TheoryData<RegisteredParts, PluginPartKinds> Behind() => new()
    {
        { RegisteredParts.None, PluginPartKinds.None },
        { RegisteredParts.At(PluginPartKinds.Registrations, V), PluginPartKinds.None },
        { RegisteredParts.At(PluginPartKinds.AlertSubscribers, "1.0.0"), PluginPartKinds.AlertSubscribers },
        { RegisteredParts.At(PluginPartKinds.AlertSubscribers, null), PluginPartKinds.AlertSubscribers },
        {
            RegisteredParts.At(PluginPartKinds.WorkflowBlocks | PluginPartKinds.AlertSubscribers, "1.0.0")
                .With(PluginPartKinds.AlertSubscribers, V),
            PluginPartKinds.WorkflowBlocks
        },
    };

    [Theory]
    [MemberData(nameof(Behind))]
    public void A_kind_is_behind_when_the_replica_loaded_it_and_its_loaded_version_differs(
        RegisteredParts loaded, PluginPartKinds behind)
    {
        loaded.BehindOf(V).Should().Be(behind);
    }

    [Fact]
    public void A_kind_recorded_at_the_target_drops_out_and_the_kinds_still_behind_stay()
    {
        var kinds = PluginPartKinds.WorkflowBlocks | PluginPartKinds.AlertSubscribers;
        var loaded = RegisteredParts.At(kinds, "1.0.0").With(PluginPartKinds.WorkflowBlocks, V);

        loaded.BehindOf(V).Should().Be(PluginPartKinds.AlertSubscribers);
    }

    [Fact]
    public void Every_kind_recorded_at_the_target_leaves_nothing_behind()
    {
        var loaded = RegisteredParts.At(PluginPartKinds.WorkflowBlocks | PluginPartKinds.AlertSubscribers, "1.0.0")
            .With(PluginPartKinds.WorkflowBlocks, V)
            .With(PluginPartKinds.AlertSubscribers, V);

        loaded.BehindOf(V).Should().Be(PluginPartKinds.None);
    }
}
