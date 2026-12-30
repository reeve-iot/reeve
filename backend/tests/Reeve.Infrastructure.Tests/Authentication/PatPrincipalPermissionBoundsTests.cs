using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authentication;
using Reeve.Application.Generations;
using Reeve.Contracts;
using Reeve.Domain.Authorization;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Persistence;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class PatPrincipalPermissionBoundsTests
{
    private readonly ReeveDbContext dbContext = CreateInMemoryDbContext();
    private readonly ISystemClock systemClock = CreateClock();

    [Fact]
    public async Task A_scoped_token_is_narrowed_by_its_scope()
    {
        var (service, userId) = await ArrangeAdministratorAsync();
        var issued = await service.IssueAsync(new PatIssueRequest(
            userId, "narrow", null, ScopesJson: ScopeJson("devices.view")));

        var principal = (await service.ResolveAsync(issued.RawToken, "Pat")).Principal!;

        PermissionsOf(principal).Should().BeEquivalentTo([PermissionCodes.DevicesView]);
    }

    [Fact]
    public async Task A_token_cannot_exceed_its_OWNERS_permissions()
    {
        var (service, userId) = await ArrangeMemberWithOnlyAsync(PermissionCodes.DevicesView);
        var issued = await service.IssueAsync(userId, "unscoped", null);

        var principal = (await service.ResolveAsync(issued.RawToken, "Pat")).Principal!;

        PermissionsOf(principal).Should().BeEquivalentTo([PermissionCodes.DevicesView]);
        PermissionsOf(principal).Should().NotContain(PermissionCodes.DevicesControl);
    }

    [Fact]
    public async Task A_right_the_memory_no_longer_holds_is_gone_from_the_token_on_the_next_request()
    {
        var (arranged, userId) = await ArrangeMemberWithOnlyAsync(PermissionCodes.DevicesView, PermissionCodes.DevicesControl);
        var issued = await arranged.IssueAsync(userId, "script", null);
        var access = Substitute.For<IConfigView<AccessState>>();
        var service = Service(access, new DatabaseUserGrantSource(dbContext));

        access.TryGet().Returns(StateOf(userId, PermissionCodes.DevicesView, PermissionCodes.DevicesControl));
        PermissionsOf((await service.ResolveAsync(issued.RawToken, "Pat")).Principal!)
            .Should().BeEquivalentTo([PermissionCodes.DevicesView, PermissionCodes.DevicesControl]);

        access.TryGet().Returns(StateOf(userId, PermissionCodes.DevicesView));
        PermissionsOf((await service.ResolveAsync(issued.RawToken, "Pat")).Principal!)
            .Should().BeEquivalentTo([PermissionCodes.DevicesView]);
    }

    [Theory]
    [InlineData(UserStatus.Disabled)]
    [InlineData(UserStatus.Pending)]
    public async Task An_owner_who_is_not_active_is_refused_although_the_memory_still_holds_the_rights(UserStatus status)
    {
        var (arranged, userId) = await ArrangeMemberWithOnlyAsync(PermissionCodes.DevicesView);
        var issued = await arranged.IssueAsync(userId, "script", null);
        var service = Service(AccessViews.Of(StateOf(userId, PermissionCodes.DevicesView)), new DatabaseUserGrantSource(dbContext));
        var owner = await dbContext.Users.SingleAsync(user => user.Id == userId);
        dbContext.Entry(owner).Property(user => user.Status).CurrentValue = status;
        await dbContext.SaveChangesAsync();

        var result = await service.ResolveAsync(issued.RawToken, "Pat");

        result.Reason.Should().Be(PatRejectionReason.Revoked);
        result.TokenId.Should().Be(issued.Token.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_replica_that_does_not_know_the_owner_reads_the_rights_from_the_database(bool isLoaded)
    {
        var (service, userId) = await ArrangeMemberWithOnlyAsync(PermissionCodes.DevicesView);
        var issued = await service.IssueAsync(userId, "script", null);
        var state = isLoaded ? StateOf(Guid.NewGuid(), PermissionCodes.DevicesControl) : null;

        var result = await Service(AccessViews.Of(state), new DatabaseUserGrantSource(dbContext)).ResolveAsync(issued.RawToken, "Pat");

        PermissionsOf(result.Principal!).Should().BeEquivalentTo([PermissionCodes.DevicesView]);
    }

    private static AccessState StateOf(Guid userId, params string[] codes) =>
        AccessState.Build(new AccessRows([(userId, UserStatus.Active)], [.. codes.Select(code => (userId, code))], [], [], []));

    private PersonalAccessTokenService Service(IConfigView<AccessState> access, IUserGrantSource grants) => new(
        dbContext,
        systemClock,
        Substitute.For<Microsoft.Extensions.Logging.ILogger<PersonalAccessTokenService>>(),
        Substitute.For<IHubCredentialRevocationNotifier>(),
        Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All,
        access,
        grants);

    private static string ScopeJson(params string[] permissionCodes) =>
        PatScopeJson.Serialize(new PatScope(
            PatPermissionFilter.Explicit(permissionCodes),
            new PatDeviceFilter { Mode = PatDeviceFilterMode.All }));

    private static IReadOnlyCollection<string> PermissionsOf(ClaimsPrincipal principal) =>
        principal.FindAll(AuthenticationConstants.PermissionsClaim).Select(c => c.Value).ToArray();

    private async Task<(PersonalAccessTokenService Service, Guid UserId)> ArrangeAdministratorAsync() =>
        await ArrangeUserWithAsync([.. PermissionCodes.All]);

    private async Task<(PersonalAccessTokenService Service, Guid UserId)> ArrangeMemberWithOnlyAsync(
        params string[] permissionCodes) => await ArrangeUserWithAsync(permissionCodes);

    private async Task<(PersonalAccessTokenService Service, Guid UserId)> ArrangeUserWithAsync(
        IReadOnlyCollection<string> permissionCodes)
    {
        var role = new Role(Guid.NewGuid(), "Test Role", "system", isSystem: false);
        dbContext.Roles.Add(role);

        foreach (var code in permissionCodes)
        {
            var permission = new Permission(Guid.NewGuid(), code, code, "system", isSystem: true);
            dbContext.Permissions.Add(permission);
            dbContext.RolePermissions.Add(new RolePermission(role.Id, permission.Id));
        }

        var userId = Guid.NewGuid();
        dbContext.Users.Add(new User(userId, "pat_user", "PAT User", "pat@example.com", UserStatus.Active, false));
        dbContext.UserRoles.Add(new UserRole(userId, role.Id, DateTimeOffset.UtcNow));
        await dbContext.SaveChangesAsync();

        return (Service(AccessViews.Over(dbContext), new DatabaseUserGrantSource(dbContext)), userId);
    }

    private static ReeveDbContext CreateInMemoryDbContext()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;
        return new ReeveDbContext(options);
    }

    private static ISystemClock CreateClock()
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(DateTimeOffset.UtcNow);
        return clock;
    }
}
