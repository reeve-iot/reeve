using Reeve.Tests.Shared;
using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins.Cluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster;

public sealed class PluginGenerationGuardTests
{
    private const string Type = "acme.driver";

    private readonly FakePluginConfigView _store = new();
    private int _published;

    private PluginGenerationGuard Guard() => new(_store);

    private static PluginGrant Granting(string type, params string[] codes) =>
        new(Guid.Parse("00000000-0000-0000-0000-0000000000a1"), type, codes, [], [], DateTimeOffset.UtcNow);

    private PluginGrantState PublishGrants(PluginGrantState? previous, params PluginGrant[] grants)
    {
        var state = PluginGrantState.Build(grants, previous);
        _store.Publish(grants: state);
        return state;
    }

    private bool Arm(PluginConfig? builtOn, string type = Type) =>
        Guard().TryArm(type, builtOn, () => { _published++; return true; });

    [Fact]
    public void An_arm_whose_type_gained_its_first_grant_row_since_it_began_publishes_nothing()
    {
        PublishGrants(null, Granting("acme.other", "http.outbound"));
        var builtOn = Guard().BeginBuild();
        PublishGrants(_store.TryGet()!.Grants, Granting(Type, "devices.read"));

        Arm(builtOn).Should().BeFalse();

        _published.Should().Be(0);
    }

    [Fact]
    public void An_arm_built_on_the_grant_Current_still_holds_publishes()
    {
        PublishGrants(null, Granting(Type, "devices.read"));

        Arm(Guard().BeginBuild()).Should().BeTrue();

        _published.Should().Be(1);
    }

    [Fact]
    public void An_arm_built_on_a_grant_that_moved_since_publishes_nothing()
    {
        var first = PublishGrants(null, Granting(Type, "devices.read"));
        var builtOn = Guard().BeginBuild();
        PublishGrants(first, Granting(Type));

        Arm(builtOn).Should().BeFalse();

        _published.Should().Be(0, "the arm is dropped and the next sync cycle arms the trigger on the new grant");
    }

    [Fact]
    public void An_arm_superseded_only_by_another_types_grant_publishes_once_on_the_newer_generation()
    {
        var first = PublishGrants(null, Granting(Type, "devices.read"));
        var builtOn = Guard().BeginBuild();
        PublishGrants(first, Granting(Type, "devices.read"), Granting("acme.other", "http.outbound"));

        Arm(builtOn).Should().BeTrue();

        _published.Should().Be(1);
    }

    [Fact]
    public void An_arm_that_began_before_the_first_generation_is_refused_once_there_is_one()
    {
        Arm(builtOn: null).Should().BeTrue("with no generation anywhere there is nothing to be stale against");

        PublishGrants(null, Granting(Type, "devices.read"));
        Arm(builtOn: null).Should().BeFalse("nothing was read from a generation, and the next build begins on one");
    }
}
