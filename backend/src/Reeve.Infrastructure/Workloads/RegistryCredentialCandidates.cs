using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Workloads;

internal sealed record RegistryCredentialCandidate(string Slug, Guid CredentialId);

internal interface IRegistryCredentialCandidates
{
    Task<IReadOnlyList<RegistryCredentialCandidate>> ReadAsync(CancellationToken cancellationToken);
}

internal sealed class EfRegistryCredentialCandidates(ReeveDbContext db) : IRegistryCredentialCandidates
{
    public async Task<IReadOnlyList<RegistryCredentialCandidate>> ReadAsync(CancellationToken cancellationToken) =>
        await db.PluginRepositories
            .AsNoTracking()
            .Where(r => r.IsEnabled
                && r.Provider == PluginRepositoryProvider.Oci
                && r.CredentialId != null)
            .Select(r => new RegistryCredentialCandidate(r.Slug, r.CredentialId!.Value))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
}
