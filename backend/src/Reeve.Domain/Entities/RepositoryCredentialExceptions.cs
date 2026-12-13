namespace Reeve.Domain.Entities;

public sealed class InvalidRepositoryCredentialHostException(string? value)
    : DomainException(
        $"'{value}' is not a repository host. Give a host (gitlab.example.org), a host and port "
        + "(gitlab.example.org:8443) or an http(s) URL with no path (https://gitlab.example.org).")
{
    public const string Code = Reeve.Contracts.RepositoryCredentialHostFormat.InvalidHostCode;

    public string Reason { get; } = Code;
}
