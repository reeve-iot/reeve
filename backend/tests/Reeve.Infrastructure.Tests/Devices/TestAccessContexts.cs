using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Authorization;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Tests.Devices;

internal static class TestAccessContexts
{
    public static DeviceAccessContextProvider Create(ReeveDbContext dbContext, IAuthorizationService authorizationService)
    {
        var accessor = Substitute.For<ICurrentUserAccessor>();
        accessor.Principal.Returns((System.Security.Claims.ClaimsPrincipal?)null);
        return Create(dbContext, authorizationService, accessor);
    }

    public static DeviceAccessContextProvider Create(
        ReeveDbContext dbContext, IAuthorizationService authorizationService, ICurrentUserAccessor currentUserAccessor)
        => new(AccessViews.Over(dbContext), authorizationService, currentUserAccessor,
            HomeConfigs.Over(dbContext), NullLogger<DeviceAccessContextProvider>.Instance);
}
