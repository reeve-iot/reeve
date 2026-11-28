using Reeve.Application.Configuration;

namespace Reeve.Application.Repositories;

public interface IRepositoryCredentialStore
{
    Task<RepositoryCredentialDto> CreateAsync(Guid userId, string host, string label, string plaintextToken, CancellationToken cancellationToken = default, CapabilityCaller caller = CapabilityCaller.Actor);

    Task<IReadOnlyList<RepositoryCredentialDto>> ListAsync(CancellationToken cancellationToken = default);

    Task DeleteAsync(Guid userId, Guid credentialId, CancellationToken cancellationToken = default, CapabilityCaller caller = CapabilityCaller.Actor);

    Task<string?> GetTokenAsync(Guid credentialId, CancellationToken cancellationToken = default);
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
