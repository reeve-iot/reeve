using System.Net;
using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authentication;
using Reeve.Contracts;
using Reeve.Domain.Authorization;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class PatScopeEffectivePermissionTests
{
    private readonly ReeveDbContext dbContext;
    private readonly ISystemClock systemClock;

    public PatScopeEffectivePermissionTests()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;
        dbContext = new ReeveDbContext(options);
        systemClock = Substitute.For<ISystemClock>();
        systemClock.UtcNow.Returns(DateTimeOffset.UtcNow);
    }

    private async Task<Guid> SeedUserWithPermissionsAsync(params string[] permissionCodes)
    {
        var userId = Guid.NewGuid();
        var roleId = Guid.NewGuid();

        dbContext.Roles.Add(new Role(roleId, $"role-{roleId:N}", "test", false));

        foreach (var code in permissionCodes)
        {
            var permId = Guid.NewGuid();
            dbContext.Permissions.Add(new Permission(permId, code, code, "test", false));
            dbContext.RolePermissions.Add(new RolePermission(roleId, permId));
        }

        var user = new User(userId, $"user-{userId:N}", $"user-{userId:N}", $"{userId:N}@test.com", UserStatus.Active, false);
        dbContext.Users.Add(user);
        dbContext.UserRoles.Add(new UserRole(userId, roleId, systemClock.UtcNow));
        await dbContext.SaveChangesAsync();
        return userId;
    }

    private PersonalAccessTokenService CreateService()
        => new(dbContext, systemClock, Substitute.For<Microsoft.Extensions.Logging.ILogger<PersonalAccessTokenService>>(),
            Substitute.For<IHubCredentialRevocationNotifier>(), Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, AccessViews.Over(dbContext), new DatabaseUserGrantSource(dbContext));

    [Fact]
    public async Task Token_with_explicit_permissions_resolves_intersection_not_union()
    {
        var userId = await SeedUserWithPermissionsAsync(PermissionCodes.DevicesControl, PermissionCodes.AuditView);
        var service = CreateService();

        var scopeJson = PatScopeJson.Serialize(new PatScope(
            PatPermissionFilter.Explicit(new[] { PermissionCodes.DevicesView, PermissionCodes.DevicesControl }),
            new PatDeviceFilter { Mode = PatDeviceFilterMode.All }));

        var issueResult = await service.IssueAsync(new PatIssueRequest(userId, "intersection-test", null, ScopesJson: scopeJson));
        var resolveResult = await service.ResolveAsync(issueResult.RawToken, PatAuthenticationDefaults.SchemeName);

        resolveResult.Succeeded.Should().BeTrue();
        var principal = resolveResult.Principal!;
        var effectivePermissions = principal.FindAll(AuthenticationConstants.PermissionsClaim)
            .Select(c => c.Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        effectivePermissions.Should().Contain(PermissionCodes.DevicesControl,
            "devices.control is in both token and user");
        effectivePermissions.Should().NotContain(PermissionCodes.DevicesView,
            "user does not have devices.view");
        effectivePermissions.Should().NotContain(PermissionCodes.AuditView,
            "token does not list audit.view");
    }

    [Fact]
    public async Task Token_null_scopes_grants_all_user_permissions()
    {
        var userId = await SeedUserWithPermissionsAsync(PermissionCodes.DevicesView, PermissionCodes.DevicesControl);
        var service = CreateService();

        var issueResult = await service.IssueAsync(new PatIssueRequest(userId, "full-access", null, ScopesJson: null));
        var resolveResult = await service.ResolveAsync(issueResult.RawToken, PatAuthenticationDefaults.SchemeName);

        resolveResult.Succeeded.Should().BeTrue();
        var principal = resolveResult.Principal!;
        var effectivePermissions = principal.FindAll(AuthenticationConstants.PermissionsClaim)
            .Select(c => c.Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        effectivePermissions.Should().Contain(PermissionCodes.DevicesView);
        effectivePermissions.Should().Contain(PermissionCodes.DevicesControl);
    }

    [Fact]
    public async Task Token_wildcard_scope_grants_all_user_permissions_within_the_ceiling()
    {
        var userId = await SeedUserWithPermissionsAsync(
            PermissionCodes.DevicesView, PermissionCodes.NotificationsSend, PermissionCodes.AuditView);
        var service = CreateService();

        var scopeJson = PatScopeJson.Serialize(PatScope.FullAccess);
        var issueResult = await service.IssueAsync(new PatIssueRequest(userId, "wildcard-test", null, ScopesJson: scopeJson));
        var resolveResult = await service.ResolveAsync(issueResult.RawToken, PatAuthenticationDefaults.SchemeName);

        resolveResult.Succeeded.Should().BeTrue();
        var principal = resolveResult.Principal!;
        var effectivePermissions = principal.FindAll(AuthenticationConstants.PermissionsClaim)
            .Select(c => c.Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        effectivePermissions.Should().Contain(PermissionCodes.DevicesView);
        effectivePermissions.Should().Contain(PermissionCodes.NotificationsSend);

        effectivePermissions.Contains(PermissionCodes.AuditView)
            .Should().Be(PatCapabilityCeiling.Allowed.Contains(PermissionCodes.AuditView));
    }

    [Fact]
    public async Task Token_cannot_escalate_beyond_user_permissions()
    {
        var userId = await SeedUserWithPermissionsAsync(PermissionCodes.DevicesView);
        var service = CreateService();

        var scopeJson = PatScopeJson.Serialize(new PatScope(
            PatPermissionFilter.Explicit(new[] { PermissionCodes.DevicesView, PermissionCodes.AuditView }),
            new PatDeviceFilter { Mode = PatDeviceFilterMode.All }));

        var issueResult = await service.IssueAsync(new PatIssueRequest(userId, "escalation-test", null, ScopesJson: scopeJson));
        var resolveResult = await service.ResolveAsync(issueResult.RawToken, PatAuthenticationDefaults.SchemeName);

        resolveResult.Succeeded.Should().BeTrue();
        var effectivePermissions = resolveResult.Principal!
            .FindAll(AuthenticationConstants.PermissionsClaim)
            .Select(c => c.Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        effectivePermissions.Should().NotContain(PermissionCodes.AuditView,
            "a token CANNOT grant a permission the user does not have");
        effectivePermissions.Should().Contain(PermissionCodes.DevicesView);
    }

    [Fact]
    public async Task Resolved_principal_has_pat_token_id_claim()
    {
        var userId = await SeedUserWithPermissionsAsync(PermissionCodes.DevicesView);
        var service = CreateService();

        var issueResult = await service.IssueAsync(new PatIssueRequest(userId, "claims-test", null));
        var resolveResult = await service.ResolveAsync(issueResult.RawToken, PatAuthenticationDefaults.SchemeName);

        resolveResult.Succeeded.Should().BeTrue();
        var tokenIdClaim = resolveResult.Principal!.FindFirst(PatScopeClaims.TokenIdClaim);
        tokenIdClaim.Should().NotBeNull();
        Guid.TryParse(tokenIdClaim!.Value, out _).Should().BeTrue();
    }

    [Fact]
    public async Task Resolved_principal_has_scope_json_claim_when_scope_set()
    {
        var userId = await SeedUserWithPermissionsAsync(PermissionCodes.DevicesView);
        var service = CreateService();

        var scopeJson = PatScopeJson.Serialize(new PatScope(
            PatPermissionFilter.Explicit(new[] { PermissionCodes.DevicesView }),
            new PatDeviceFilter { Mode = PatDeviceFilterMode.All }));

        var issueResult = await service.IssueAsync(new PatIssueRequest(userId, "scope-claim-test", null, ScopesJson: scopeJson));
        var resolveResult = await service.ResolveAsync(issueResult.RawToken, PatAuthenticationDefaults.SchemeName);

        resolveResult.Succeeded.Should().BeTrue();
        var scopeClaim = resolveResult.Principal!.FindFirst(PatScopeClaims.ScopeJsonClaim);
        scopeClaim.Should().NotBeNull("the scope claim must be attached when a scope is configured");
    }

    [Fact]
    public async Task Resolved_principal_has_ip_allowlist_claim_when_set()
    {
        var userId = await SeedUserWithPermissionsAsync(PermissionCodes.DevicesView);
        var service = CreateService();

        const string ipAllowlistJson = "[\"10.0.0.0/8\"]";
        var issueResult = await service.IssueAsync(new PatIssueRequest(userId, "ip-claim-test", null, IpAllowlistJson: ipAllowlistJson));
        var resolveResult = await service.ResolveAsync(issueResult.RawToken, PatAuthenticationDefaults.SchemeName);

        resolveResult.Succeeded.Should().BeTrue();
        var ipClaim = resolveResult.Principal!.FindFirst(PatScopeClaims.IpAllowlistJsonClaim);
        ipClaim.Should().NotBeNull("the IP allowlist claim must be attached when an allowlist is configured");
        ipClaim!.Value.Should().Contain("10.0.0.0/8");
    }

    [Fact]
    public async Task Resolved_principal_does_not_have_ip_allowlist_claim_when_null()
    {
        var userId = await SeedUserWithPermissionsAsync(PermissionCodes.DevicesView);
        var service = CreateService();

        var issueResult = await service.IssueAsync(new PatIssueRequest(userId, "no-ip-claim-test", null, IpAllowlistJson: null));
        var resolveResult = await service.ResolveAsync(issueResult.RawToken, PatAuthenticationDefaults.SchemeName);

        resolveResult.Succeeded.Should().BeTrue();
        var ipClaim = resolveResult.Principal!.FindFirst(PatScopeClaims.IpAllowlistJsonClaim);
        ipClaim.Should().BeNull("no IP allowlist claim when IpAllowlistJson is null");
    }
}
