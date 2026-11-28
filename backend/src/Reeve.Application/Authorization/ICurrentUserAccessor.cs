using System.Security.Claims;

namespace Reeve.Application.Authorization;

public interface ICurrentUserAccessor
{
    Guid? UserId { get; }

    ClaimsPrincipal? Principal { get; }
}
