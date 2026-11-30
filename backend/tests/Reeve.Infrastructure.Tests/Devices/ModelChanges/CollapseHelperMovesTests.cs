using AwesomeAssertions;
using Reeve.Infrastructure.Devices.ModelChanges;

namespace Reeve.Infrastructure.Tests.Devices.ModelChanges;

public sealed class CollapseHelperMovesTests
{
    private static CollapseHelperRef Helper(string name) => new(Guid.NewGuid(), name);

    [Fact]
    public void A_helper_whose_name_is_free_on_the_new_device_moves()
    {
        var lamp = Helper("lamp");

        var (move, stay) = CollapseHelperMoves.Choose([lamp], new HashSet<string>());

        move.Should().Equal(lamp);
        stay.Should().BeEmpty();
    }

    [Fact]
    public void A_helper_named_like_one_the_new_device_already_has_stays_instead_of_breaking_the_unique_name()
    {
        var clash = Helper("lamp");
        var free = Helper("away");

        var (move, stay) = CollapseHelperMoves.Choose([clash, free], new HashSet<string> { "lamp" });

        move.Should().Equal(free);
        stay.Should().Equal(clash);
    }

    [Fact]
    public void Two_helpers_of_one_device_never_both_claim_a_name_and_the_taken_set_grows_with_the_moves()
    {
        var taken = new HashSet<string>();
        var first = CollapseHelperMoves.Choose([Helper("lamp")], taken);
        var second = CollapseHelperMoves.Choose([Helper("lamp")], taken);

        first.Move.Should().HaveCount(1);
        second.Move.Should().BeEmpty();
        second.Stay.Should().HaveCount(1);
    }
}
