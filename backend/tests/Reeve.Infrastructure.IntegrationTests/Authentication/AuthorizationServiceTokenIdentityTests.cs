using System.Security.Claims;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Infrastructure.IntegrationTests.Authentication;

[Collection("InfrastructureIntegration")]
public sealed class AuthorizationServiceTokenIdentityTests
{
    private readonly ISystemClock _clock = Substitute.For<ISystemClock>();

    public AuthorizationServiceTokenIdentityTests()
    {
        _clock.UtcNow.Returns(DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task GetPermissionCodesAsync_narrows_to_the_token_claims_when_the_token_belongs_to_the_requested_user()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetPermissionCodesAsync_narrows_to_the_token_claims_when_the_token_belongs_to_the_requested_user));
        var owner = AddUser(dbContext, "owner", SeedIds.AdministratorRoleId);
        await dbContext.SaveChangesAsync();

        var service = NewService(dbContext, PatPrincipal(owner.Id, PermissionCodes.DevicesView));
        var permissions = await service.GetPermissionCodesAsync(owner.Id);

        permissions.Should().Equal(new[] { PermissionCodes.DevicesView },
            "a token request is answered from the already-intersected claim set, not the owner's full role set");
    }

    [Fact]
    public async Task GetPermissionCodesAsync_answers_from_the_requested_users_roles_when_another_users_token_is_ambient()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetPermissionCodesAsync_answers_from_the_requested_users_roles_when_another_users_token_is_ambient));
        var subject = AddUser(dbContext, "subject", SeedIds.HouseholdMemberRoleId);
        var tokenHolder = AddUser(dbContext, "token-holder", SeedIds.AdministratorRoleId);
        await dbContext.SaveChangesAsync();

        var service = NewService(dbContext, PatPrincipal(tokenHolder.Id, PermissionCodes.UsersManage, PermissionCodes.DevicesView));
        var permissions = await service.GetPermissionCodesAsync(subject.Id);

        permissions.Should().NotContain(PermissionCodes.UsersManage,
            "the token holder's rights must never be reported as the subject's");
        permissions.Should().Contain(PermissionCodes.DevicesView,
            "the subject's own roles answer the question that was asked");
    }

    [Fact]
    public async Task GetPermissionCodesAsync_does_not_report_a_revoked_permission_the_ambient_token_still_carries()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetPermissionCodesAsync_does_not_report_a_revoked_permission_the_ambient_token_still_carries));
        var subject = AddUser(dbContext, "revoked", roleId: null);
        var tokenHolder = AddUser(dbContext, "token-holder", SeedIds.HouseholdMemberRoleId);
        await dbContext.SaveChangesAsync();

        var service = NewService(dbContext, PatPrincipal(tokenHolder.Id, PermissionCodes.DevicesView));
        var permissions = await service.GetPermissionCodesAsync(subject.Id);

        permissions.Should().BeEmpty();
    }

    [Fact]
    public async Task GetEffectiveDeviceAccessAsync_denies_a_revoked_user_while_another_users_token_is_ambient()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetEffectiveDeviceAccessAsync_denies_a_revoked_user_while_another_users_token_is_ambient));
        var subject = AddUser(dbContext, "revoked", roleId: null);
        var tokenHolder = AddUser(dbContext, "token-holder", SeedIds.HouseholdMemberRoleId);
        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(dbContext, deviceId, "zigbee/cam-1", "Camera", "Camera", null, DeviceAvailability.Online, DateTimeOffset.UtcNow);
        await dbContext.SaveChangesAsync();

        var service = NewService(dbContext, PatPrincipal(tokenHolder.Id, PermissionCodes.DevicesView, PermissionCodes.DevicesControl));
        var access = await service.GetEffectiveDeviceAccessAsync(subject.Id, deviceId);

        access.CanView.Should().BeFalse("device access resolves on the subject's own rights, not on the ambient token's");
        access.CanControl.Should().BeFalse();
    }

    [Fact]
    public async Task GetPermissionCodesAsync_refuses_a_token_principal_that_carries_no_user_identity()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetPermissionCodesAsync_refuses_a_token_principal_that_carries_no_user_identity));
        var user = AddUser(dbContext, "member", SeedIds.HouseholdMemberRoleId);
        await dbContext.SaveChangesAsync();

        var identityless = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(PatScopeClaims.TokenIdClaim, Guid.NewGuid().ToString()),
                new Claim(AuthenticationConstants.PermissionsClaim, PermissionCodes.UsersManage),
            ],
            PatAuthenticationDefaults.SchemeName));
        var service = NewService(dbContext, identityless);

        var act = () => service.GetPermissionCodesAsync(user.Id);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task GetGrantablePermissionCodesAsync_clamps_an_administrators_narrow_token_to_its_scope()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetGrantablePermissionCodesAsync_clamps_an_administrators_narrow_token_to_its_scope));
        var owner = AddUser(dbContext, "admin-owner", SeedIds.AdministratorRoleId);
        await dbContext.SaveChangesAsync();

        var service = NewService(dbContext, PatPrincipal(owner.Id, PermissionCodes.UsersManage));
        var grantable = await service.GetGrantablePermissionCodesAsync(owner.Id);

        grantable.Should().NotBeNull("a token's grants are bounded by the token's own set, not by its owner's role row");
        grantable!.Should().Contain(PermissionCodes.UsersManage);
        grantable.Should().NotContain(PermissionCodes.RolesManage);
        grantable.Should().NotContain(PermissionCodes.HomeManage);
    }

    [Fact]
    public async Task GetGrantablePermissionCodesAsync_leaves_an_administrators_session_unlimited()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetGrantablePermissionCodesAsync_leaves_an_administrators_session_unlimited));
        var owner = AddUser(dbContext, "admin-owner", SeedIds.AdministratorRoleId);
        await dbContext.SaveChangesAsync();

        var service = NewService(dbContext, CookiePrincipal(owner.Id));
        var grantable = await service.GetGrantablePermissionCodesAsync(owner.Id);

        grantable.Should().BeNull();
    }

    [Fact]
    public async Task EnsureCanManageTargetUserAsync_refuses_another_administrator_through_a_built_in_administrators_narrow_token()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(EnsureCanManageTargetUserAsync_refuses_another_administrator_through_a_built_in_administrators_narrow_token));
        var builtIn = AddBuiltInAdministrator(dbContext);
        var otherAdmin = AddUser(dbContext, "other-admin", SeedIds.AdministratorRoleId);
        await dbContext.SaveChangesAsync();

        var service = NewService(dbContext, PatPrincipal(builtIn.Id, PermissionCodes.UsersManage));
        var act = () => service.EnsureCanManageTargetUserAsync(builtIn.Id, otherAdmin.Id);

        await act.Should().ThrowAsync<UserManagementForbiddenException>();
    }

    [Fact]
    public async Task EnsureCanManageTargetUserAsync_lets_the_built_in_administrators_session_manage_another_administrator()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(EnsureCanManageTargetUserAsync_lets_the_built_in_administrators_session_manage_another_administrator));
        var builtIn = AddBuiltInAdministrator(dbContext);
        var otherAdmin = AddUser(dbContext, "other-admin", SeedIds.AdministratorRoleId);
        await dbContext.SaveChangesAsync();

        var service = NewService(dbContext, CookiePrincipal(builtIn.Id));
        var act = () => service.EnsureCanManageTargetUserAsync(builtIn.Id, otherAdmin.Id);

        await act.Should().NotThrowAsync();
    }

    private static User AddBuiltInAdministrator(ReeveDbContext dbContext)
    {
        var user = new User(Guid.NewGuid(), "builtin-admin", "Built-in", "builtin-admin@example.com", UserStatus.Active, true);
        dbContext.Users.Add(user);
        dbContext.UserRoles.Add(new UserRole(user.Id, SeedIds.AdministratorRoleId, DateTimeOffset.UtcNow));
        return user;
    }

    private static ClaimsPrincipal CookiePrincipal(Guid userId) =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString())], SessionCookieDefaults.SchemeName));

    private static User AddUser(ReeveDbContext dbContext, string name, Guid? roleId)
    {
        var user = new User(Guid.NewGuid(), name, name, $"{name}@example.com", UserStatus.Active, false);
        dbContext.Users.Add(user);
        if (roleId.HasValue)
        {
            dbContext.UserRoles.Add(new UserRole(user.Id, roleId.Value, DateTimeOffset.UtcNow));
        }

        return user;
    }

    private AuthorizationService NewService(ReeveDbContext dbContext, ClaimsPrincipal principal)
    {
        var accessor = Substitute.For<ICurrentUserAccessor>();
        accessor.Principal.Returns(principal);
        return new AuthorizationService(dbContext, AccessViews.Over(dbContext), HomeConfigs.Over(dbContext), _clock, currentUserAccessor: accessor);
    }

    private static ClaimsPrincipal PatPrincipal(Guid userId, params string[] permissionCodes)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, userId.ToString()),
            new(AuthenticationConstants.TokenTypeClaim, AuthenticationConstants.AccessTokenType),
            new(PatScopeClaims.TokenIdClaim, Guid.NewGuid().ToString()),
        };
        claims.AddRange(permissionCodes.Select(code => new Claim(AuthenticationConstants.PermissionsClaim, code)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, PatAuthenticationDefaults.SchemeName));
    }
}
