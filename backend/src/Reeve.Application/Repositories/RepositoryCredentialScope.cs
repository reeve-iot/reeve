namespace Reeve.Application.Repositories;

public static class RepositoryCredentialScope
{
    public const string UnscopedReason = "credential_unscoped";

    public const string UnscopedDetail =
        "A credential is attached to a GitLab repository only when its URL uses https and names the project "
        + "(https://<host>/<group>/<project>), and to an index only when its URL uses https, so that the token "
        + "reaches that project or index and nothing else.";
}

public sealed class RepositoryCredentialWithheldException(string url, Exception? inner = null)
    : Exception(
        $"The credential configured for '{url}' was not sent. {RepositoryCredentialScope.UnscopedDetail} "
        + "Remove the credential, or add the source again with its full https URL."
        + (inner is null ? string.Empty : $" The request without it failed: {inner.Message}"),
        inner)
{
    public string Url { get; } = url;
}
