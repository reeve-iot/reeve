using AwesomeAssertions;
using Reeve.Domain.Entities;

namespace Reeve.Domain.Tests;

public sealed class BuiltInAdministratorInvariantTests
{
    private static readonly Guid MemberRoleId = Guid.NewGuid();
    private static readonly DateTimeOffset Now = new(2026, 9, 26, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(UserStatus.Disabled)]
    [InlineData(UserStatus.Pending)]
    public void The_built_in_administrator_cannot_be_taken_out_of_Active(UserStatus status)
    {
        var admin = BuiltInAdministrator();

        var act = () => admin.SetStatus(status);

        act.Should().Throw<BuiltInAdministratorProtectedException>().Which.UserId.Should().Be(admin.Id);
        admin.Status.Should().Be(UserStatus.Active);
    }

    [Fact]
    public void Any_other_account_can_be_disabled()
    {
        var user = new User(Guid.NewGuid(), "second-admin", "Second", null, UserStatus.Active, false);

        user.SetStatus(UserStatus.Disabled);

        user.Status.Should().Be(UserStatus.Disabled);
    }

    [Fact]
    public void A_built_in_administrator_disabled_before_the_rule_can_be_edited_and_re_enabled()
    {
        var admin = new User(Guid.NewGuid(), "admin", "Admin", null, UserStatus.Disabled, true);

        admin.SetStatus(UserStatus.Disabled);
        admin.Status.Should().Be(UserStatus.Disabled);

        admin.SetStatus(UserStatus.Active);
        admin.Status.Should().Be(UserStatus.Active);
    }

    [Fact]
    public void The_built_in_administrator_cannot_be_given_a_role_set_without_Administrator()
    {
        var admin = BuiltInAdministrator();

        var act = () => admin.ReplaceRoles([MemberRoleId], Now);

        act.Should().Throw<BuiltInAdministratorProtectedException>().Which.UserId.Should().Be(admin.Id);
        admin.UserRoles.Select(role => role.RoleId).Should().Equal(Role.AdministratorId);
    }

    [Fact]
    public void The_built_in_administrator_can_take_a_role_beside_Administrator()
    {
        var admin = BuiltInAdministrator();

        admin.ReplaceRoles([Role.AdministratorId, MemberRoleId], Now);

        admin.UserRoles.Select(role => role.RoleId).Should().BeEquivalentTo([Role.AdministratorId, MemberRoleId]);
    }

    [Fact]
    public void Any_other_account_can_lose_Administrator()
    {
        var user = new User(Guid.NewGuid(), "second-admin", "Second", null, UserStatus.Active, false);
        user.AssignRole(Role.AdministratorId, Now);

        user.ReplaceRoles([MemberRoleId], Now);

        user.UserRoles.Select(role => role.RoleId).Should().Equal(MemberRoleId);
    }

    [Fact]
    public void Replacing_roles_keeps_the_assignment_date_of_a_role_the_account_already_had()
    {
        var user = new User(Guid.NewGuid(), "member", "Member", null, UserStatus.Active, false);
        user.AssignRole(MemberRoleId, Now);

        user.ReplaceRoles([MemberRoleId, Role.AdministratorId], Now.AddDays(1));

        user.UserRoles.Single(role => role.RoleId == MemberRoleId).AssignedAtUtc.Should().Be(Now);
        user.UserRoles.Single(role => role.RoleId == Role.AdministratorId).AssignedAtUtc.Should().Be(Now.AddDays(1));
    }

    private static User BuiltInAdministrator()
    {
        var admin = new User(Guid.NewGuid(), "admin", "Admin", null, UserStatus.Active, true);
        admin.AssignRole(Role.AdministratorId, Now);
        return admin;
    }
}
