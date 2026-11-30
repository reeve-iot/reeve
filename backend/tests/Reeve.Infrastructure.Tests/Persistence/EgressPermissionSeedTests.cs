using AwesomeAssertions;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Tests.Persistence;

public sealed class EgressPermissionSeedTests
{
    [Fact]
    public void Every_rbac_code_still_has_a_backing_seeded_permission_row()
        => PermissionCodes.All.Should().BeSubsetOf(ReeveDatabaseInitializer.SeededPermissionCodes);
}
