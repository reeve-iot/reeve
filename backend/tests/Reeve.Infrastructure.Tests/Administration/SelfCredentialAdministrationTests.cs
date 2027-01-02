using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Administration;
using Reeve.Application.Authentication;
using Reeve.Application.Authorization;
using Reeve.Application.Configuration;
using Reeve.Contracts;
using Reeve.Infrastructure.Administration;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.Tests.Administration;

public sealed class SelfCredentialAdministrationTests : IAsyncDisposable
{
    private readonly Guid _actorId = Guid.NewGuid();
    private readonly Guid _otherUserId = Guid.NewGuid();
    private readonly ReeveDbContext _dbContext = new(
        new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    public ValueTask DisposeAsync() => _dbContext.DisposeAsync();

    public static TheoryData<string> CredentialAndAccessOperations =>
    [
        "set password", "link identity", "device access", "device time windows", "scene access", "scene time windows",
    ];

    private sealed class TierGuardReached() : Exception("tier guard reached");

    private AdministrationService Service()
    {
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.EnsureCanManageTargetUserAsync(default, default, default)
            .ReturnsForAnyArgs(Task.FromException(new TierGuardReached()));
        return new AdministrationService(
            _dbContext,
            NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), null!, null!, Substitute.For<IPasswordHasher>(), Substitute.For<IPasswordPolicyValidator>(),
            authorization, Substitute.For<ISessionStore>(), Substitute.For<IHubCredentialRevocationNotifier>(),
            Substitute.For<ISystemClock>(), Substitute.For<IOidcSettingsReader>(), Substitute.For<ISignInMethodReader>(), null!, DeploymentCapabilities.All,
            Substitute.For<Reeve.Application.Locations.IUserPresenceDeviceRemoval>(), SignInAudits.Recorded);
    }

    private Task Run(string operation, Guid targetUserId)
    {
        var service = Service();
        var token = CancellationToken.None;
        return operation switch
        {
            "set password" => service.UpdateUserAsync(_actorId, targetUserId, new UpdateAdminUserRequest("U", null, "Active", "Pa55!word-new"), cancellationToken: token),
            "edit profile" => service.UpdateUserAsync(_actorId, targetUserId, new UpdateAdminUserRequest("U", null, "Active", null), cancellationToken: token),
            "link identity" => service.LinkExternalIdentityAsync(_actorId, targetUserId, new LinkExternalIdentityRequest(Guid.NewGuid(), "sub"), cancellationToken: token),
            "device access" => service.UpdateUserDeviceAccessAsync(_actorId, targetUserId, Guid.NewGuid(), new UpdateUserDeviceAccessRequest(null), cancellationToken: token),
            "device time windows" => service.SetUserDeviceTimeWindowsAsync(_actorId, targetUserId, Guid.NewGuid(), new SetDeviceAccessTimeWindowsRequest([]), cancellationToken: token),
            "scene access" => service.UpdateUserSceneAccessAsync(_actorId, targetUserId, Guid.NewGuid(), new UpdateUserSceneAccessRequest(null), cancellationToken: token),
            "scene time windows" => service.SetUserSceneTimeWindowsAsync(_actorId, targetUserId, Guid.NewGuid(), new SetSceneAccessTimeWindowsRequest([]), cancellationToken: token),
            _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, null),
        };
    }

    [Theory]
    [MemberData(nameof(CredentialAndAccessOperations))]
    public async Task An_administrator_cannot_change_their_own_credentials_or_access_through_the_admin_routes(string operation)
    {
        var act = () => Run(operation, _actorId);

        await act.Should().ThrowAsync<SelfCredentialAdministrationException>();
    }

    [Theory]
    [MemberData(nameof(CredentialAndAccessOperations))]
    public async Task The_same_change_on_another_user_goes_on_to_the_tier_guard(string operation)
    {
        var act = () => Run(operation, _otherUserId);

        await act.Should().ThrowAsync<TierGuardReached>();
    }

    [Fact]
    public async Task An_administrator_may_still_edit_their_own_profile_without_a_password()
    {
        var act = () => Run("edit profile", _actorId);

        await act.Should().ThrowAsync<TierGuardReached>();
    }
}
