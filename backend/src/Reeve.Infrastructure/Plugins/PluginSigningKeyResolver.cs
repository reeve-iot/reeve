using Reeve.Application.Plugins;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Plugins;

public readonly record struct SigningKeyCandidate(string PublicKeyMlDsa65, string? SignedByIdentifier, bool Pinned = false)
{
    public bool AcceptsSigner(string? manifestSignedBy) =>
        string.IsNullOrWhiteSpace(manifestSignedBy)
        || string.IsNullOrWhiteSpace(SignedByIdentifier)
        || string.Equals(manifestSignedBy.Trim(), SignedByIdentifier.Trim(), StringComparison.Ordinal);
}

public static class PluginSigningKeyResolver
{
    public static IReadOnlyList<SigningKeyCandidate> Resolve(
        string? repositoryPublicKeyMlDsa65,
        string? repositorySignedByIdentifier,
        TrustedKeysConfig trusted)
    {
        if (!string.IsNullOrWhiteSpace(repositoryPublicKeyMlDsa65))
        {
            return [new SigningKeyCandidate(
                repositoryPublicKeyMlDsa65.Trim(),
                string.IsNullOrWhiteSpace(repositorySignedByIdentifier) ? null : repositorySignedByIdentifier.Trim(),
                Pinned: true)];
        }

        var candidates = new List<SigningKeyCandidate>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var entry in trusted.Trusted)
        {
            if (!seen.Add(entry.PublicKeyMlDsa65)) continue;
            candidates.Add(new SigningKeyCandidate(entry.PublicKeyMlDsa65, entry.SignedByIdentifier));
        }

        return candidates;
    }

    public static IReadOnlyList<SigningKeyCandidate> ResolveForRepository(PluginRepository repo, TrustedKeysConfig trusted)
        => Resolve(repo.PublicKeyMlDsa65, repo.SignedByIdentifier, trusted);

    public static IReadOnlyList<SigningKeyCandidate> ResolveWithoutRepository(string? verifiedUnderKey, TrustedKeysConfig trusted)
    {
        var candidates = Resolve(null, null, trusted);
        if (string.IsNullOrWhiteSpace(verifiedUnderKey))
            return candidates;

        var stored = PluginManifestSignatureValidator.CanonicalPublicKey(verifiedUnderKey.Trim());
        return trusted.Revoked.Contains(stored) || candidates.Any(candidate => candidate.PublicKeyMlDsa65 == stored)
            ? candidates
            : [new SigningKeyCandidate(stored, null), .. candidates];
    }

    public static IReadOnlyList<SigningKeyCandidate> ThatAccept(IReadOnlyList<SigningKeyCandidate> candidates, string? manifestSignedBy)
        => candidates.Where(c => c.AcceptsSigner(manifestSignedBy)).ToList();
}
