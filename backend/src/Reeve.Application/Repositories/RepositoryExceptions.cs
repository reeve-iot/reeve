namespace Reeve.Application.Repositories;

public sealed class RepositoryCredentialAttachRefusedException(string reason, string detail) : Exception(detail)
{
    public const string HostMismatchReason = "credential_host_mismatch";

    public const string HostUnreadableReason = "credential_host_unreadable";

    public string Reason { get; } = reason;
}

public sealed class RepositorySyncFailedException(string message) : Exception(message);
