namespace Reeve.Application.Plugins;

public sealed record TrustedKeyEntry(string PublicKeyEd25519, string? SignedByIdentifier, string? Note);

public sealed record TrustedKeysConfig(IReadOnlyList<TrustedKeyEntry> Trusted, IReadOnlyList<string> Revoked)
{
    public static TrustedKeysConfig Empty { get; } = new([], []);
}
