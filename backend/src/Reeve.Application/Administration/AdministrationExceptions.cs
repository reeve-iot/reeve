namespace Reeve.Application.Administration;

public sealed class UserNotFoundException(Guid userId) : Exception($"User '{userId}' was not found.")
{
    public Guid UserId { get; } = userId;
}

public sealed class RoleNotFoundException(Guid roleId) : Exception($"Role '{roleId}' was not found.")
{
    public Guid RoleId { get; } = roleId;
}

public sealed class RoleMutationNotAllowedException(Guid roleId) : Exception($"Role '{roleId}' cannot be modified.")
{
    public Guid RoleId { get; } = roleId;
}

public sealed class DeleteRoleNotAllowedException(Guid roleId) : Exception($"Role '{roleId}' cannot be deleted.")
{
    public Guid RoleId { get; } = roleId;
}

public sealed class CannotDeleteSelfException(Guid userId) : Exception($"User '{userId}' cannot delete their own account.")
{
    public Guid UserId { get; } = userId;
}

public sealed class LastAdministratorException(Guid userId) : Exception($"User '{userId}' is the last administrator. At least one administrator must remain.")
{
    public Guid UserId { get; } = userId;
}

public sealed class RoleInUseException(Guid roleId, int assignedUserCount) : Exception($"Role '{roleId}' is still assigned to {assignedUserCount} user(s) and cannot be deleted.")
{
    public Guid RoleId { get; } = roleId;
    public int AssignedUserCount { get; } = assignedUserCount;
}

public sealed class InvalidEmailFormatException(string email)
    : Exception($"The email address '{email}' is not a valid email address.")
{
    public string Email { get; } = email;
}

public sealed class DuplicateEmailException(string email)
    : Exception("A user with the same email address already exists.")
{
    public string Email { get; } = email;
}

public sealed class UserOwnsResourcesException(Guid userId, string resourceSummary)
    : Exception($"User '{userId}' owns resources that must be reassigned or removed before deletion: {resourceSummary}.")
{
    public Guid UserId { get; } = userId;
    public string ResourceSummary { get; } = resourceSummary;
}

public sealed class BridgeIdentityInUseException(Guid userId, string name)
    : Exception($"The Matter bridge acts for {name}. Choose another user on the Matter bridge page first.")
{
    public Guid UserId { get; } = userId;
}

public sealed class ExternalIdentityLinkNotFoundException(Guid linkId)
    : Exception($"External identity link '{linkId}' was not found.")
{
    public Guid LinkId { get; } = linkId;
}

public sealed class WouldLeaveNoSignInMethodException(Guid userId)
    : Exception($"The operation would leave user '{userId}' with no usable way to sign in.")
{
    public Guid UserId { get; } = userId;

    public string Remedy { get; init; } = "Set a password on this account first, then unlink.";
}

public sealed class RoleEscalationNotAllowedException(string message) : UnauthorizedAccessException(message);
