using AwesomeAssertions;
using Reeve.Infrastructure.Devices.ModelChanges;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.ModelChanges;

public sealed class RehomeCarryPlanTests
{
    [Theory]
    [InlineData(true, true, true, true)]
    [InlineData(true, false, true, false)]
    [InlineData(false, true, true, true)]
    [InlineData(false, false, false, false)]
    public void Exposure_is_copied_to_a_new_device_and_handed_back_only_by_a_device_the_move_retires(
        bool targetCreated, bool ownerRetired, bool copies, bool releases)
    {
        var plan = RehomeCarryPlan.For(targetCreated, ownerRetired);

        plan.CopyExposure.Should().Be(copies);
        plan.ReleaseOwner.Should().Be(releases);
    }
}
