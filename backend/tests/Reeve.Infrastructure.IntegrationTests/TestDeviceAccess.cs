using NSubstitute;
using Reeve.Application.Authorization;
using Reeve.Contracts;

namespace Reeve.Infrastructure.IntegrationTests;

internal static class TestDeviceAccess
{
    public static IAuthorizationService SeeingEveryDevice(this IAuthorizationService authorization)
    {
        authorization.GetEffectiveDeviceAccessAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => new EffectiveDeviceAccessResponse(call.ArgAt<Guid>(1), true, true, "RolePermissions", null, false, true));
        return authorization;
    }

    public static ICurrentUserAccessor SessionCaller()
    {
        var accessor = Substitute.For<ICurrentUserAccessor>();
        accessor.Principal.Returns((System.Security.Claims.ClaimsPrincipal?)null);
        return accessor;
    }
}
