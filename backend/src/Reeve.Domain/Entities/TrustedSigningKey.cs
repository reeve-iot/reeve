namespace Reeve.Domain.Entities;

public sealed class TrustedSigningKey
{
    public const int PublicKeyBytes = 1952;
    public const int PublicKeyBase64Length = 2604;

    private TrustedSigningKey()
    {
    }

    public TrustedSigningKey(
        Guid id,
        string publicKeyMlDsa65,
        string? signedByIdentifier,
        Guid trustedByUserId,
        DateTimeOffset trustedAtUtc,
        string? note)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Trusted key id is required.", nameof(id)) : id;
        PublicKeyMlDsa65 = NormalizeKey(publicKeyMlDsa65);
        SignedByIdentifier = Blank(signedByIdentifier) ? null : signedByIdentifier!.Trim();
        TrustedByUserId = trustedByUserId == Guid.Empty
            ? throw new ArgumentException("Trusting user id is required.", nameof(trustedByUserId))
            : trustedByUserId;
        TrustedAtUtc = trustedAtUtc;
        Note = Blank(note) ? null : note!.Trim();
    }

    public Guid Id { get; private set; }

    public string PublicKeyMlDsa65 { get; private set; } = null!;

    public string? SignedByIdentifier { get; private set; }

    public Guid TrustedByUserId { get; private set; }

    public DateTimeOffset TrustedAtUtc { get; private set; }

    public string? Note { get; private set; }

    public DateTimeOffset? RevokedAtUtc { get; private set; }

    public Guid? RevokedByUserId { get; private set; }

    public bool IsActive => RevokedAtUtc is null;

    public void Revoke(Guid revokedByUserId, DateTimeOffset revokedAtUtc)
    {
        if (RevokedAtUtc is not null) return;
        RevokedByUserId = revokedByUserId == Guid.Empty
            ? throw new ArgumentException("Revoking user id is required.", nameof(revokedByUserId))
            : revokedByUserId;
        RevokedAtUtc = revokedAtUtc;
    }

    public void Reinstate(Guid trustedByUserId, DateTimeOffset trustedAtUtc)
    {
        TrustedByUserId = trustedByUserId == Guid.Empty
            ? throw new ArgumentException("Trusting user id is required.", nameof(trustedByUserId))
            : trustedByUserId;
        TrustedAtUtc = trustedAtUtc;
        RevokedAtUtc = null;
        RevokedByUserId = null;
    }

    private static bool Blank(string? v) => string.IsNullOrWhiteSpace(v);

    private static string NormalizeKey(string publicKeyMlDsa65)
    {
        if (Blank(publicKeyMlDsa65))
            throw new ArgumentException("Public key is required.", nameof(publicKeyMlDsa65));

        var trimmed = publicKeyMlDsa65.Trim();
        if (trimmed.Length != PublicKeyBase64Length)
            throw new ArgumentException(
                $"An ML-DSA-65 public key is {PublicKeyBase64Length} base64 characters; got {trimmed.Length}.",
                nameof(publicKeyMlDsa65));

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(trimmed);
        }
        catch (FormatException ex)
        {
            throw new ArgumentException("Public key is not valid base64.", nameof(publicKeyMlDsa65), ex);
        }

        return bytes.Length == PublicKeyBytes
            ? trimmed
            : throw new ArgumentException(
                $"An ML-DSA-65 public key must decode to {PublicKeyBytes} bytes; got {bytes.Length}.",
                nameof(publicKeyMlDsa65));
    }
}
