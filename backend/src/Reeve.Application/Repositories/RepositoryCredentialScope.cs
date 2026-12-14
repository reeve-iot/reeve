namespace Reeve.Application.Repositories;

public static class RepositoryCredentialScope
{
    public const string UnscopedReason = "credential_unscoped";

    public const string OutOfScopeReason = "credential_out_of_scope";

    public const string UnscopedDetail =
        "A credential is attached to a repository only when its URL uses https (a repository on plain http never "
        + "receives a token), to a GitLab repository only when the URL also names the project "
        + "(https://<host>/<group>/<project>), and to an index only when its URL uses https, so that the token "
        + "reaches that project, repository or index and nothing else.";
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

public sealed record RepositoryToken(string RepositoryUrl, string Value);
