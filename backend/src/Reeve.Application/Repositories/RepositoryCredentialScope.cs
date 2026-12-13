namespace Reeve.Application.Repositories;

public static class RepositoryCredentialScope
{
    public const string UnscopedReason = "credential_unscoped";

    public const string OutOfScopeReason = "credential_out_of_scope";

    public const string UnscopedDetail =
        "A credential is attached to a GitLab repository only when its URL uses https and names the project "
        + "(https://<host>/<group>/<project>), and to an index only when its URL uses https, so that the token "
        + "reaches that project or index and nothing else.";
}

public sealed class RepositoryCredentialWithheldException : Exception
{
    public RepositoryCredentialWithheldException(string url, Exception? inner = null)
        : base(
            $"The credential configured for '{url}' was not sent. {RepositoryCredentialScope.UnscopedDetail} "
            + "Remove the credential, or add the source again with its full https URL."
            + (inner is null ? string.Empty : $" The request without it failed: {inner.Message}"),
            inner)
    {
        Url = url;
        Reason = RepositoryCredentialScope.UnscopedReason;
    }

    private RepositoryCredentialWithheldException(string url, Uri request, string failure)
        : base(
            $"The credential configured for '{url}' was not sent to {request.Scheme}://{request.Authority}, which is "
            + $"outside the repository it belongs to, and the request without it failed: {failure}")
    {
        Url = url;
        Reason = RepositoryCredentialScope.OutOfScopeReason;
    }

    public string Url { get; }

    public string Reason { get; }

    public static RepositoryCredentialWithheldException OutOfScope(string url, Uri request, string failure) =>
        new(url, request, failure);
}

public sealed class RepositoryCredentialAttachRefusedException(string reason, string detail) : Exception(detail)
{
    public const string HostMismatchReason = "credential_host_mismatch";

    public const string HostUnreadableReason = "credential_host_unreadable";

    public string Reason { get; } = reason;
}

public sealed record RepositoryToken(string RepositoryUrl, string Value);
