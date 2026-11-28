using Reeve.Application.Plugins;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Plugins;

public readonly record struct SigningKeyCandidate(string PublicKeyEd25519, string? SignedByIdentifier, bool Pinned = false)
{
    public bool AcceptsSigner(string? manifestSignedBy) =>
        string.IsNullOrWhiteSpace(manifestSignedBy)
        || string.IsNullOrWhiteSpace(SignedByIdentifier)
        || string.Equals(manifestSignedBy.Trim(), SignedByIdentifier.Trim(), StringComparison.Ordinal);
}

public static class PluginSigningKeyResolver
{
    public static IReadOnlyList<SigningKeyCandidate> Resolve(
        string? repositoryPublicKeyEd25519,
        string? repositorySignedByIdentifier,
        TrustedKeysConfig trusted)
    {
        if (!string.IsNullOrWhiteSpace(repositoryPublicKeyEd25519))
        {
            return [new SigningKeyCandidate(
                repositoryPublicKeyEd25519.Trim(),
                string.IsNullOrWhiteSpace(repositorySignedByIdentifier) ? null : repositorySignedByIdentifier.Trim(),
                Pinned: true)];
        }

        var candidates = new List<SigningKeyCandidate>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var entry in trusted.Trusted)
        {
            if (!seen.Add(entry.PublicKeyEd25519)) continue;
            candidates.Add(new SigningKeyCandidate(entry.PublicKeyEd25519, entry.SignedByIdentifier));
        }

        return candidates;
    }

    public static IReadOnlyList<SigningKeyCandidate> ResolveForRepository(PluginRepository repo, TrustedKeysConfig trusted)
        => Resolve(repo.PublicKeyEd25519, repo.SignedByIdentifier, trusted);

    public static IReadOnlyList<SigningKeyCandidate> ThatAccept(IReadOnlyList<SigningKeyCandidate> candidates, string? manifestSignedBy)
        => candidates.Where(c => c.AcceptsSigner(manifestSignedBy)).ToList();
}
