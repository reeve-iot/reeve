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
            _dbContext,
            NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), null!, null!, _hasher, Substitute.For<IPasswordPolicyValidator>(),
            Substitute.For<IAuthorizationService>(), _sessions, _hubRevocations,
            Substitute.For<ISystemClock>(), Substitute.For<IOidcSettingsReader>(), Substitute.For<ISignInMethodReader>(), null!, DeploymentCapabilities.All, Substitute.For<Reeve.Application.Locations.IUserPresenceDeviceRemoval>(), SignInAudits.Recorded);
    }

    private async Task<User> SeedUserAsync(string passwordHash)
    {
        var user = new User(Guid.NewGuid(), "member", "Member", null, UserStatus.Active, false);
        _dbContext.Users.Add(user);
        _dbContext.LocalCredentials.Add(new LocalCredential(user.Id, passwordHash, false, false, DateTimeOffset.UnixEpoch, null));

        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();
        return user;
    }

    [Fact]
    public async Task A_profile_only_edit_of_an_active_user_leaves_credentials_and_sessions_alone()
    {
        var user = await SeedUserAsync(passwordHash: "old-hash");

        var response = await Service().UpdateUserAsync(
            _actorId, user.Id, new UpdateAdminUserRequest("Renamed", null, "Active", null));

        response.DisplayName.Should().Be("Renamed");
        await _hubRevocations.DidNotReceiveWithAnyArgs().RevokeUserAsync(default, default);
        await _sessions.DidNotReceiveWithAnyArgs().AnnounceUserSessionsEndedAsync(default);
        _hasher.DidNotReceiveWithAnyArgs().HashPassword(default!);
    }
}
