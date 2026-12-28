using NSubstitute;
using Reeve.Application.Authorization;
using Reeve.Domain.Permissions;

namespace Reeve.Infrastructure.Tests.Authorization;

internal static class PermissionHolder
{
    public static IAuthorizationService Of(params string[] codes) =>
        Grant(Substitute.For<IAuthorizationService>(), codes);

    public static IAuthorizationService Unrestricted()
    {
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>(PermissionCodes.All));
        return authorization;
    }

    public static IAuthorizationService Grant(IAuthorizationService authorization, params string[] codes)
    {
        authorization.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>(codes));
        authorization.EnsurePermissionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => codes.Contains(call.ArgAt<string>(1))
                ? Task.CompletedTask
                : Task.FromException(new UnauthorizedAccessException("denied")));
        return authorization;
    }
}
