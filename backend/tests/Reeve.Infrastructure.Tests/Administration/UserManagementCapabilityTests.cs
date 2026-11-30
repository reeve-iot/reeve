using AwesomeAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Administration;
using Reeve.Application.Authentication;
using Reeve.Application.Authorization;
using Reeve.Application.Configuration;
using Reeve.Contracts;
using Reeve.Infrastructure.Administration;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Tests.Authentication;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.RateLimiting;
using Reeve.Tests.Shared.Fakes;
using IAuditWriter = Reeve.Application.Auditing.IAuditWriter;
using Xunit;

namespace Reeve.Infrastructure.Tests.Administration;

public sealed class UserManagementCapabilityTests : IAsyncDisposable
{
    private static readonly DeploymentCapabilities Off = DeploymentCapabilities.Off(CapabilitySwitches.UserManagement);

    private readonly Guid _actorId = Guid.NewGuid();
    private readonly Guid _targetId = Guid.NewGuid();
    private PatAudit AdminRevokeAll => new(_actorId, "auth.pat.admin-revoked-all");
    private readonly ReeveDbContext _dbContext = new(
        new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    public ValueTask DisposeAsync() => _dbContext.DisposeAsync();

    public static TheoryData<string> Operations =>
    [
        "create user", "edit user", "delete user", "create role", "edit role", "delete role", "assign roles",
        "link identity", "unlink identity", "device access", "device time windows", "scene access", "scene time windows",
    ];

    private AdministrationService Service(IDeploymentCapabilities capabilities)
    {
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.EnsurePermissionAsync(default, default!, default)
            .ReturnsForAnyArgs(Task.FromException(new UnauthorizedAccessException("gate passed")));
        return new AdministrationService(
            _dbContext, null!, null!, Substitute.For<IPasswordHasher>(), Substitute.For<IPasswordPolicyValidator>(),
            authorization, Substitute.For<ISessionStore>(), Substitute.For<IHubCredentialRevocationNotifier>(),
            Substitute.For<ISystemClock>(), Substitute.For<IOidcSettingsReader>(), Substitute.For<ISignInMethodReader>(),
            Substitute.For<Reeve.Cluster.IChangeLog>(), null!, capabilities, Substitute.For<Reeve.Application.Abstractions.IAcknowledgedWriteFollowUp>(), NSubstitute.Substitute.For<Reeve.Application.Locations.IUserPresenceDeviceRemoval>());
    }

    private Task Run(AdministrationService service, string operation, CapabilityCaller caller = CapabilityCaller.Actor)
    {
        var token = CancellationToken.None;
        return operation switch
        {
            "create user" => service.CreateUserAsync(_actorId, new CreateAdminUserRequest("u", "U", null, "Active", "Pa55!word-1", null), token, caller),
            "edit user" => service.UpdateUserAsync(_actorId, _targetId, new UpdateAdminUserRequest("U", null, "Active", null), token, caller),
            "delete user" => service.DeleteUserAsync(_actorId, _targetId, token, caller),
            "create role" => service.CreateRoleAsync(_actorId, new CreateAdminRoleRequest("r", "d", []), token, caller),
            "edit role" => service.UpdateRoleAsync(_actorId, _targetId, new UpdateAdminRoleRequest("r", "d", []), token, caller),
            "delete role" => service.DeleteRoleAsync(_actorId, _targetId, token, caller),
            "assign roles" => service.UpdateUserRolesAsync(_actorId, _targetId, new UpdateUserRolesRequest([]), token, caller),
            "link identity" => service.LinkExternalIdentityAsync(_actorId, _targetId, new LinkExternalIdentityRequest(Guid.NewGuid(), "sub"), token, caller),
            "unlink identity" => service.UnlinkExternalIdentityAsync(_actorId, _targetId, Guid.NewGuid(), token, caller),
            "device access" => service.UpdateUserDeviceAccessAsync(_actorId, _targetId, Guid.NewGuid(), new UpdateUserDeviceAccessRequest(null), token, caller),
            "device time windows" => service.SetUserDeviceTimeWindowsAsync(_actorId, _targetId, Guid.NewGuid(), new SetDeviceAccessTimeWindowsRequest([]), token, caller),
            "scene access" => service.UpdateUserSceneAccessAsync(_actorId, _targetId, Guid.NewGuid(), new UpdateUserSceneAccessRequest(null), token, caller),
            "scene time windows" => service.SetUserSceneTimeWindowsAsync(_actorId, _targetId, Guid.NewGuid(), new SetSceneAccessTimeWindowsRequest([]), token, caller),
            _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, null),
        };
    }

    [Theory]
    [MemberData(nameof(Operations))]
    public async Task Write_is_refused_when_user_management_is_off(string operation)
    {
        var act = () => Run(Service(Off), operation);

        (await act.Should().ThrowAsync<CapabilitySwitchedOffException>())
            .Which.Capability.Should().Be("user-management");
    }

    [Theory]
    [MemberData(nameof(Operations))]
    public async Task Write_passes_the_gate_when_user_management_is_on(string operation)
    {
        var act = () => Run(Service(DeploymentCapabilities.All), operation);

        await act.Should().ThrowAsync<UnauthorizedAccessException>().WithMessage("gate passed");
    }

    [Theory]
    [MemberData(nameof(Operations))]
    public async Task System_caller_passes_the_gate_while_user_management_is_off(string operation)
    {
        var act = () => Run(Service(Off), operation, CapabilityCaller.System);

        await act.Should().ThrowAsync<UnauthorizedAccessException>().WithMessage("gate passed");
    }

    [Fact]
    public async Task Lists_stay_open_when_user_management_is_off()
    {
        var service = Service(Off);

        var users = () => service.GetUsersAsync(_actorId);
        var roles = () => service.GetRolesAsync(_actorId);

        await users.Should().ThrowAsync<UnauthorizedAccessException>().WithMessage("gate passed");
        await roles.Should().ThrowAsync<UnauthorizedAccessException>().WithMessage("gate passed");
    }

    private WebAuthnService WebAuthn(IDeploymentCapabilities capabilities)
    {
        var options = Options.Create(new WebAuthnOptions
        {
            RpId = "test.example.com",
            RpName = "Reeve Test",
            AllowedOrigins = ["https://test.example.com"],
            ChallengeTtlSeconds = 300,
        });
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(DateTimeOffset.UtcNow);
        var cache = new MemoryCache(new MemoryCacheOptions());
        return new WebAuthnService(
            _dbContext,
            new InMemoryWebAuthnChallengeStore(cache, options),
            new InMemoryTotpChallengeStore(cache),
            CheapHashing.Passwords(),
            clock,
            Substitute.For<IAuditWriter>(),
            Substitute.For<IBackupCodeService>(),
            capabilities,
            options);
    }

    [Fact]
    public async Task Clearing_another_users_passkeys_is_refused_when_user_management_is_off()
    {
        var act = () => WebAuthn(Off).AdminClearAllAsync(_targetId, _actorId);

        (await act.Should().ThrowAsync<CapabilitySwitchedOffException>()).Which.Capability.Should().Be("user-management");
    }

    [Fact]
    public async Task Clearing_another_users_passkeys_works_when_user_management_is_on_and_for_the_system_caller()
    {
        (await WebAuthn(DeploymentCapabilities.All).AdminClearAllAsync(_targetId, _actorId)).Should().Be(0);
        (await WebAuthn(Off).AdminClearAllAsync(_targetId, _actorId, caller: CapabilityCaller.System)).Should().Be(0);
    }

    [Fact]
    public async Task Revoking_every_token_of_a_user_is_refused_when_user_management_is_off()
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(DateTimeOffset.UtcNow);
        var tokens = new PersonalAccessTokenService(
            _dbContext, clock, NullLogger<PersonalAccessTokenService>.Instance,
            Substitute.For<IHubCredentialRevocationNotifier>(), Off);
        var issued = await new PersonalAccessTokenService(
            _dbContext, clock, NullLogger<PersonalAccessTokenService>.Instance,
            Substitute.For<IHubCredentialRevocationNotifier>(), DeploymentCapabilities.All)
            .IssueAsync(new PatIssueRequest(_targetId, "ci", null));

        var act = () => tokens.RevokeAllForUserAsync(_targetId, AdminRevokeAll);

        (await act.Should().ThrowAsync<CapabilitySwitchedOffException>()).Which.Capability.Should().Be("user-management");
        (await tokens.RevokeAsync(_targetId, issued.Token.Id, new PatAudit(_targetId, "auth.pat.revoked"))).Should().BeTrue();
        (await tokens.ListForUserAsync(_targetId)).Should().ContainSingle();
    }

    [Fact]
    public async Task Revoking_every_token_of_a_user_works_when_user_management_is_on_and_for_the_system_caller()
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(DateTimeOffset.UtcNow);
        PersonalAccessTokenService Tokens(IDeploymentCapabilities capabilities) => new(
            _dbContext, clock, NullLogger<PersonalAccessTokenService>.Instance,
            Substitute.For<IHubCredentialRevocationNotifier>(), capabilities);
        await Tokens(DeploymentCapabilities.All).IssueAsync(new PatIssueRequest(_targetId, "one", null));
        await Tokens(DeploymentCapabilities.All).IssueAsync(new PatIssueRequest(_targetId, "two", null));

        (await Tokens(DeploymentCapabilities.All).RevokeAllForUserAsync(_targetId, AdminRevokeAll)).Should().HaveCount(2);
        await Tokens(DeploymentCapabilities.All).IssueAsync(new PatIssueRequest(_targetId, "three", null));
        (await Tokens(Off).RevokeAllForUserAsync(_targetId, AdminRevokeAll, caller: CapabilityCaller.System)).Should().HaveCount(1);
    }
}
