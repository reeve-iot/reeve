using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Administration;
using Reeve.Application.Authentication;
using Reeve.Application.Authorization;
using Reeve.Application.Configuration;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Administration;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.Tests.Administration;

public sealed class AdministrationUserUpdateTests : IAsyncDisposable
{
    private readonly Guid _actorId = Guid.NewGuid();
    private readonly ReeveDbContext _dbContext = new(
        new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly IPasswordHasher _hasher = Substitute.For<IPasswordHasher>();
    private readonly ISessionStore _sessions = Substitute.For<ISessionStore>();
    private readonly IHubCredentialRevocationNotifier _hubRevocations = Substitute.For<IHubCredentialRevocationNotifier>();

    public ValueTask DisposeAsync() => _dbContext.DisposeAsync();

    private AdministrationService Service()
    {
        _hasher.HashPassword(Arg.Any<string>()).Returns("hashed");
        return new AdministrationService(
            _dbContext, null!, null!, _hasher, Substitute.For<IPasswordPolicyValidator>(),
            Substitute.For<IAuthorizationService>(), _sessions, _hubRevocations,
            Substitute.For<ISystemClock>(), Substitute.For<IOidcSettingsReader>(), Substitute.For<ISignInMethodReader>(),
            Substitute.For<Reeve.Cluster.IChangeLog>(), null!, DeploymentCapabilities.All,
            Substitute.For<IAcknowledgedWriteFollowUp>(), Substitute.For<Reeve.Application.Locations.IUserPresenceDeviceRemoval>());
    }

    private async Task<User> SeedUserAsync(UserStatus status = UserStatus.Active, string? passwordHash = null, bool administrator = false)
    {
        var user = new User(Guid.NewGuid(), "member", "Member", null, status, false);
        _dbContext.Users.Add(user);
        if (passwordHash is not null)
        {
            _dbContext.LocalCredentials.Add(new LocalCredential(user.Id, passwordHash, false, false, DateTimeOffset.UnixEpoch, null));
        }

        if (administrator)
        {
            var role = new Role(Guid.NewGuid(), "Admins", "Administrators", isSystem: true);
            _dbContext.Roles.Add(role);
            user.AssignRole(role.Id, DateTimeOffset.UnixEpoch);
        }

        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();
        return user;
    }

    [Fact]
    public async Task Setting_a_password_on_a_user_without_one_creates_the_credential_and_ends_their_sessions()
    {
        var user = await SeedUserAsync();

        var response = await Service().UpdateUserAsync(
            _actorId, user.Id, new UpdateAdminUserRequest("Member", null, "Active", "Pa55!word-new"));

        response.HasLocalCredential.Should().BeTrue();
        (await _dbContext.LocalCredentials.SingleAsync(c => c.UserId == user.Id)).PasswordHash.Should().Be("hashed");
        await _sessions.Received(1).DeleteAllUserSessionsAsync(user.Id, Arg.Any<CancellationToken>());
        await _hubRevocations.DidNotReceiveWithAnyArgs().RevokeUserAsync(default, default);
    }

    [Fact]
    public async Task Changing_the_password_replaces_the_stored_hash_and_ends_their_sessions()
    {
        var user = await SeedUserAsync(passwordHash: "old-hash");

        await Service().UpdateUserAsync(
            _actorId, user.Id, new UpdateAdminUserRequest("Member", null, "Active", "Pa55!word-new"));

        (await _dbContext.LocalCredentials.AsNoTracking().SingleAsync(c => c.UserId == user.Id)).PasswordHash
            .Should().Be("hashed");
        await _sessions.Received(1).DeleteAllUserSessionsAsync(user.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Deactivating_an_active_user_revokes_hub_credentials_and_ends_their_sessions()
    {
        var user = await SeedUserAsync();

        var response = await Service().UpdateUserAsync(
            _actorId, user.Id, new UpdateAdminUserRequest("Member", null, "Disabled", null));

        response.Status.Should().Be("Disabled");
        await _hubRevocations.Received(1).RevokeUserAsync(user.Id, Arg.Any<CancellationToken>());
        await _sessions.Received(1).DeleteAllUserSessionsAsync(user.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_profile_only_edit_of_an_active_user_leaves_credentials_and_sessions_alone()
    {
        var user = await SeedUserAsync(passwordHash: "old-hash");

        var response = await Service().UpdateUserAsync(
            _actorId, user.Id, new UpdateAdminUserRequest("Renamed", null, "Active", null));

        response.DisplayName.Should().Be("Renamed");
        await _hubRevocations.DidNotReceiveWithAnyArgs().RevokeUserAsync(default, default);
        await _sessions.DidNotReceiveWithAnyArgs().DeleteAllUserSessionsAsync(default, default);
        _hasher.DidNotReceiveWithAnyArgs().HashPassword(default!);
    }

    [Fact]
    public async Task Deactivating_the_only_active_administrator_is_refused()
    {
        var user = await SeedUserAsync(administrator: true);

        var act = () => Service().UpdateUserAsync(
            _actorId, user.Id, new UpdateAdminUserRequest("Member", null, "Disabled", null));

        await act.Should().ThrowAsync<LastAdministratorException>();
        await _sessions.DidNotReceiveWithAnyArgs().DeleteAllUserSessionsAsync(default, default);
    }
}
