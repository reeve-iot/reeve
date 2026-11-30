using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Authorization;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Authorization;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Devices;

public sealed class DeviceAccessContextProviderTests
{
    private readonly Guid userId = Guid.NewGuid();
    private readonly Guid deviceId = Guid.NewGuid();
    private readonly MutableAccessView view;
    private readonly ICurrentUserAccessor accessor = Substitute.For<ICurrentUserAccessor>();
    private readonly IAuthorizationService authorization = Substitute.For<IAuthorizationService>();
    private readonly MemoryCache cache = new(new MemoryCacheOptions());
    private HomeConfig home = new("Cabin", 0, 0, 100, "UTC", null, null);

    public DeviceAccessContextProviderTests()
    {
        view = new MutableAccessView(BuildState(1, PermissionCodes.DevicesView));
        accessor.Principal.Returns((ClaimsPrincipal?)null);
        authorization.GetPermissionCodesAsync(userId, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<IReadOnlyCollection<string>>(accessor.Principal?
                .FindAll(AuthenticationConstants.PermissionsClaim).Select(claim => claim.Value).ToArray() ?? []));
    }

    [Fact]
    public async Task A_new_access_version_is_served_at_once_without_waiting_for_the_bound()
    {
        var sut = CreateSut();
        (await sut.GetAsync(userId, CancellationToken.None)).BaseCanView.Should().BeTrue();

        view.State = BuildState(2);

        (await sut.GetAsync(userId, CancellationToken.None)).BaseCanView.Should().BeFalse();
    }

    [Fact]
    public async Task A_token_request_never_reuses_the_sessions_context_within_one_version()
    {
        var sut = CreateSut();
        accessor.Principal.Returns((ClaimsPrincipal?)null);
        (await sut.GetAsync(userId, CancellationToken.None)).BaseCanView.Should().BeTrue();

        accessor.Principal.Returns(PatPrincipal(PermissionCodes.DevicesControl));
        var tokenContext = await sut.GetAsync(userId, CancellationToken.None);

        tokenContext.BaseCanView.Should().BeTrue();
        tokenContext.BaseCanControl.Should().BeTrue();
    }

    [Fact]
    public async Task A_token_request_decides_from_its_claims_and_a_session_from_the_states_role_codes()
    {
        var sut = CreateSut();
        accessor.Principal.Returns(PatPrincipal());
        (await sut.GetAsync(userId, CancellationToken.None)).BaseCanView.Should().BeFalse();

        accessor.Principal.Returns((ClaimsPrincipal?)null);
        var session = await sut.GetAsync(userId, CancellationToken.None);
        session.BaseCanView.Should().BeTrue();
        session.BaseCanControl.Should().BeFalse();
    }

    [Fact]
    public async Task A_replica_that_does_not_serve_refuses_with_ReplicaNotServingException()
    {
        view.State = null;

        var act = () => CreateSut().GetAsync(userId, CancellationToken.None);

        await act.Should().ThrowAsync<ReplicaNotServingException>();
    }

    [Fact]
    public async Task A_changed_home_time_zone_changes_the_window_decision_without_a_new_access_version()
    {
        var monday = new DateTimeOffset(2026, 11, 9, 12, 0, 0, TimeSpan.Zero);
        view.State = AccessState.Build(
            new AccessRows([(userId, UserStatus.Active)], [(userId, PermissionCodes.DevicesControl)], [],
                [(userId, deviceId, DayOfWeek.Monday, new TimeOnly(8, 0), new TimeOnly(17, 0))], []), 1);
        home = home with { TimeZoneId = "Europe/Warsaw" };
        var sut = CreateSut();

        var inside = DeviceAccessContextProvider.ResolveAccess(await sut.GetAsync(userId, CancellationToken.None), deviceId, monday);
        home = home with { TimeZoneId = "America/New_York" };
        var outside = DeviceAccessContextProvider.ResolveAccess(await sut.GetAsync(userId, CancellationToken.None), deviceId, monday);

        inside.CanControl.Should().BeTrue();
        outside.CanControl.Should().BeFalse();
    }

    [Fact]
    public async Task A_replica_whose_home_is_not_installed_refuses_with_ReplicaNotServingException()
    {
        var sut = new DeviceAccessContextProvider(view, cache,
            Options.Create(new AuthorizationCacheOptions { AccessContextTtl = TimeSpan.FromSeconds(5) }),
            new AuthorizationCacheClock(TimeProvider.System), authorization, accessor,
            HomeConfigs.NotServing(), NullLogger<DeviceAccessContextProvider>.Instance);

        var act = () => sut.GetAsync(userId, CancellationToken.None);

        await act.Should().ThrowAsync<ReplicaNotServingException>();
    }

    [Fact]
    public async Task The_cache_keeps_users_partitioned_within_one_access_version()
    {
        var otherUser = Guid.NewGuid();
        view.State = AccessState.Build(new AccessRows(
            [(userId, UserStatus.Active), (otherUser, UserStatus.Active)],
            [(userId, PermissionCodes.DevicesView), (otherUser, PermissionCodes.DevicesControl)],
            [], [], []), 1);
        var sut = CreateSut();

        (await sut.GetAsync(userId, CancellationToken.None)).BaseCanView.Should().BeTrue();
        var other = await sut.GetAsync(otherUser, CancellationToken.None);

        other.BaseCanView.Should().BeTrue();
        other.BaseCanControl.Should().BeTrue();
    }

    [Fact]
    public async Task A_token_request_for_another_user_uses_that_users_pinned_role_codes()
    {
        var otherUser = Guid.NewGuid();
        view.State = AccessState.Build(new AccessRows(
            [(userId, UserStatus.Active), (otherUser, UserStatus.Active)],
            [(otherUser, PermissionCodes.DevicesView)], [], [], []), 2);
        accessor.Principal.Returns(PatPrincipal(PermissionCodes.DevicesControl));

        var context = await CreateSut().GetAsync(otherUser, CancellationToken.None);

        context.BaseCanView.Should().BeTrue();
        context.BaseCanControl.Should().BeFalse();
        await authorization.DidNotReceive().GetPermissionCodesAsync(otherUser, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_token_without_a_user_identity_is_refused()
    {
        var identity = new ClaimsIdentity("Bearer");
        identity.AddClaim(new Claim(PatScopeClaims.TokenIdClaim, Guid.NewGuid().ToString()));
        accessor.Principal.Returns(new ClaimsPrincipal(identity));

        var act = () => CreateSut().GetAsync(userId, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("A personal-access-token principal carries no user identity; the effective permission set cannot be resolved.");
    }

    private DeviceAccessContextProvider CreateSut() => new(view, cache,
        Options.Create(new AuthorizationCacheOptions { AccessContextTtl = TimeSpan.FromSeconds(5) }),
        new AuthorizationCacheClock(TimeProvider.System), authorization, accessor,
        new StubHomeConfig(() => home, managed: true), NullLogger<DeviceAccessContextProvider>.Instance);

    private AccessState BuildState(long version, params string[] codes) => AccessState.Build(
        new AccessRows([(userId, UserStatus.Active)], codes.Select(code => (userId, code)).ToArray(),
            [(userId, deviceId, DeviceAccessOverrideMode.ViewOnly)], [], []), version);

    private ClaimsPrincipal PatPrincipal(params string[] codes)
    {
        var identity = new ClaimsIdentity("Bearer");
        identity.AddClaim(new Claim(PatScopeClaims.TokenIdClaim, Guid.NewGuid().ToString()));
        identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, userId.ToString()));
        foreach (var code in codes) identity.AddClaim(new Claim(AuthenticationConstants.PermissionsClaim, code));
        return new ClaimsPrincipal(identity);
    }

    private sealed class MutableAccessView(AccessState? state) : IConfigView<AccessState>
    {
        public AccessState? State { get; set; } = state;
        public AccessState? TryGet() => State;
    }
}
