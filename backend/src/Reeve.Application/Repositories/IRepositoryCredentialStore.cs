using Reeve.Application.Configuration;

namespace Reeve.Application.Repositories;

public interface IRepositoryCredentialStore
{
    Task<RepositoryCredentialDto> CreateAsync(Guid userId, string host, string label, string plaintextToken, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<RepositoryCredentialDto>> ListAsync(CancellationToken cancellationToken = default);

    Task DeleteAsync(Guid userId, Guid credentialId, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);

    Task<RepositoryTokenGrant> GetTokenAsync(Guid credentialId, Uri destination, CancellationToken cancellationToken = default);
}

public sealed record RepositoryTokenGrant(string? Token, RepositoryCredentialWithholding? Withheld)
{
    public static readonly RepositoryTokenGrant None = new(null, null);
}

public sealed record RepositoryCredentialWithholding(Guid CredentialId, string Scope, string Destination)
{
    public RepositoryCredentialOutOfScopeException Refusal(Exception? inner = null) => new(this, inner);
}

public sealed record RepositoryCredentialDto(
    Guid Id,
    string Host,
    string Label,
    Guid CreatedByUserId,
    DateTimeOffset CreatedAtUtc);

public sealed class RepositoryCredentialNotFoundException(Guid credentialId)
    : Exception($"Repository credential '{credentialId}' was not found.")
{
    public Guid CredentialId { get; } = credentialId;
}
