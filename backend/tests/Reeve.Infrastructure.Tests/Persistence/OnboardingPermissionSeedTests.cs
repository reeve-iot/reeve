using AwesomeAssertions;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Tests.Persistence;

public sealed class OnboardingPermissionSeedTests
{
    [Fact]
    public void Every_rbac_code_has_a_seeded_permission_row_so_the_admin_can_be_granted_it()
    {
        PermissionCodes.All
            .Should().BeSubsetOf(ReeveDatabaseInitializer.SeededPermissionCodes,
                because: "the Administrator role is seeded from PermissionCodes.All, so every RBAC code must have a backing seeded Permission row");
    }

    [Fact]
    public void DevicesOnboard_is_in_the_rbac_catalogue_so_the_administrator_is_granted_it()
    {
        PermissionCodes.All.Should().Contain(PermissionCodes.DevicesOnboard);
    }

    [Fact]
    public void DevicesOnboard_is_seeded_so_a_fresh_administrator_can_onboard_devices()
    {
        ReeveDatabaseInitializer.SeededPermissionCodes
            .Should().Contain(PermissionCodes.DevicesOnboard);
    }
}
