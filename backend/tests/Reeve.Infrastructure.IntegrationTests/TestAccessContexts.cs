using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Authorization;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Authorization;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests;

internal static class TestAccessContexts
{
    public static DeviceAccessContextProvider Create(ReeveDbContext db)
    {
        var accessor = Substitute.For<ICurrentUserAccessor>();
        accessor.Principal.Returns((System.Security.Claims.ClaimsPrincipal?)null);
        var authz = new AuthorizationService(db, AccessViews.Over(db), HomeConfigs.Over(db), new TestClock(DateTimeOffset.UtcNow),
            currentUserAccessor: accessor,
            patScopeFilter: new PatScopeFilter(db, Substitute.For<Reeve.Application.Auditing.IAuditWriter>()));
        return Create(db, authz, accessor);
    }

    public static DeviceAccessContextProvider Create(ReeveDbContext db, IAuthorizationService authz, ICurrentUserAccessor accessor)
        => new(AccessViews.Over(db), authz, accessor, HomeConfigs.Over(db), NullLogger<DeviceAccessContextProvider>.Instance);

    public static DeviceAccessContextProvider CreateOverStateLoadedNow(
        ReeveDbContext db, IAuthorizationService authz, ICurrentUserAccessor accessor)
        => new(AccessViews.Of(AccessViews.Read(db)), authz, accessor, HomeConfigs.Over(db), NullLogger<DeviceAccessContextProvider>.Instance);
}
