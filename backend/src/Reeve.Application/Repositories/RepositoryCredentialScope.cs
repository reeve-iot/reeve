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

public sealed class RepositoryCredentialOutOfScopeException(RepositoryCredentialWithholding withholding, Exception? inner = null)
    : Exception(
        $"The credential is scoped to '{withholding.Scope}' and the request went to '{withholding.Destination}', so the "
        + $"credential was not sent. Assign a credential whose host is '{withholding.Destination}' to this repository, "
        + "or remove the credential if the source is public."
        + (inner is null ? string.Empty : $" The request without it failed: {inner.Message}"),
        inner)
{
    public const string ReasonCode = "credential_out_of_scope";

    public string Reason => ReasonCode;

    public RepositoryCredentialWithholding Withholding { get; } = withholding;
}

public sealed class RepositoryCredentialHostInvalidException(Guid credentialId, string label, string host)
    : Exception(
        $"Repository credential '{label}' ({credentialId}) is stored with the host '{host}', which is not a host name, "
        + "host:port or https URL with no path. Its token is not sent anywhere. Delete the credential and add it again "
        + "with a valid host, then assign it to its repositories again.")
{
    public const string ReasonCode = "credential_host_invalid";

    public string Reason => ReasonCode;

    public Guid CredentialId { get; } = credentialId;
}
