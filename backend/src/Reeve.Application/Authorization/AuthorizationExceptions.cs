namespace Reeve.Application.Authorization;

public sealed class PermissionDeniedException(string permissionCode)
    : UnauthorizedAccessException($"Missing permission '{permissionCode}'.")
{
    public string PermissionCode { get; } = permissionCode;
}

public sealed class UserManagementForbiddenException(string message) : UnauthorizedAccessException(message);

public sealed class SelfCredentialAdministrationException(Guid userId)
    : UnauthorizedAccessException($"User '{userId}' changes their own credentials and access only through their own account settings.")
{
    public Guid UserId { get; } = userId;

    public static void ThrowIfSelf(Guid actorUserId, Guid targetUserId)
    {
        if (actorUserId == targetUserId)
        {
            throw new SelfCredentialAdministrationException(targetUserId);
        }
    }
}
