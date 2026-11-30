using AwesomeAssertions;
using Reeve.Infrastructure.Automations.Blocks;

namespace Reeve.Infrastructure.Tests.Automations.Blocks;

public sealed class IntPortInputTests
{
    [Fact]
    public void Exactly_int_max_is_accepted()
    {
        IntPortInput.Read((long)int.MaxValue, "Port").Should().Be(int.MaxValue);
    }

    [Fact]
    public void One_above_int_max_is_refused_by_name()
    {
        var act = () => IntPortInput.Read(int.MaxValue + 1L, "Port");

        act.Should().Throw<ArgumentException>().WithMessage("*Port*");
    }

    [Fact]
    public void A_long_far_below_int_range_stays_non_positive()
    {
        IntPortInput.Read(-4294967295L, "Port").Should().BeLessThanOrEqualTo(0);
    }

    [Fact]
    public void A_value_that_is_not_a_long_is_refused()
    {
        var act = () => IntPortInput.Read(5, "Port");

        act.Should().Throw<ArgumentException>().WithMessage("*Port*");
    }
}
