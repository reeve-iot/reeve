using AwesomeAssertions;
using Reeve.Application.Administration;
using Reeve.Domain.Entities;
using Xunit;

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class BuiltInAdministratorStatusTests
{
    [Fact]
    public void A_disabled_built_in_administrator_cannot_move_to_another_invalid_status()
    {
        var user = new User(Guid.NewGuid(), "admin", "Admin", null, UserStatus.Disabled, true);

        var act = () => user.SetStatus(UserStatus.Pending);

        act.Should().Throw<BuiltInAdministratorProtectedException>();
        user.Status.Should().Be(UserStatus.Disabled);
    }
}
