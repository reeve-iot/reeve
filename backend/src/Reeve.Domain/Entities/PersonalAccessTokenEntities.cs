namespace Reeve.Domain.Entities;

public sealed class PersonalAccessToken
{
    private PersonalAccessToken()
    {
    }

    private PersonalAccessToken(
        Guid id,
        Guid userId,
        string name,
        string tokenHash,
        string prefix,
        DateTimeOffset createdAtUtc,
        DateTimeOffset? expiresAtUtc,
        string? scopesJson,
        string? ipAllowlistJson,
        string? notes)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Token id is required.", nameof(id)) : id;
        UserId = userId == Guid.Empty ? throw new ArgumentException("User id is required.", nameof(userId)) : userId;
        Name = NormalizeRequired(name, nameof(name));
        TokenHash = NormalizeRequired(tokenHash, nameof(tokenHash));
        if (TokenHash.Length != 64)
        {
            throw new ArgumentException("Token hash must be a 64-character lowercase hex SHA-256 digest.", nameof(tokenHash));
        }

        Prefix = NormalizeRequired(prefix, nameof(prefix));
        if (Prefix.Length != 8)
        {
            throw new ArgumentException("Prefix must be exactly 8 characters.", nameof(prefix));
        }

        if (notes is { Length: > 500 })
        {
            throw new ArgumentException("Notes must be at most 500 characters.", nameof(notes));
        }

        CreatedAtUtc = createdAtUtc;
        ExpiresAtUtc = expiresAtUtc;
        ScopesJson = scopesJson;
        IpAllowlistJson = ipAllowlistJson;
        Notes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim();
    }

    public static PersonalAccessToken Create(
        Guid id,
        Guid userId,
        string name,
        string tokenHash,
        string prefix,
        DateTimeOffset createdAtUtc,
        DateTimeOffset? expiresAtUtc,
        string? scopesJson = null,
        string? ipAllowlistJson = null,
        string? notes = null)
    {
        return new PersonalAccessToken(id, userId, name, tokenHash, prefix, createdAtUtc, expiresAtUtc, scopesJson, ipAllowlistJson, notes);
    }

    public Guid Id { get; private set; }

    public Guid UserId { get; private set; }

    public User User { get; private set; } = null!;

    public string Name { get; private set; } = null!;

    public string TokenHash { get; private set; } = null!;

    public string Prefix { get; private set; } = null!;

    public string? ScopesJson { get; private set; }

    public string? IpAllowlistJson { get; private set; }

    public string? Notes { get; private set; }

    public DateTimeOffset CreatedAtUtc { get; private set; }

    public DateTimeOffset? ExpiresAtUtc { get; private set; }

    public DateTimeOffset? LastUsedAtUtc { get; private set; }

    public DateTimeOffset? RevokedAtUtc { get; private set; }

    public bool IsActiveAt(DateTimeOffset utcNow)
    {
        if (RevokedAtUtc is not null)
        {
            return false;
        }

        return !ExpiresAtUtc.HasValue || ExpiresAtUtc.Value > utcNow;
    }

    public void Revoke(DateTimeOffset revokedAtUtc)
    {
        if (RevokedAtUtc is null)
        {
            RevokedAtUtc = revokedAtUtc;
        }
    }

    public void TouchLastUsed(DateTimeOffset usedAtUtc)
    {
        LastUsedAtUtc = usedAtUtc;
    }

    private static string NormalizeRequired(string value, string paramName)
    {
        return string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("Value is required.", paramName)
            : value.Trim();
    }
}
