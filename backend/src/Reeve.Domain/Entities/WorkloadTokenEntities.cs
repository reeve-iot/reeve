namespace Reeve.Domain.Entities;

public sealed class WorkloadToken
{
    private WorkloadToken()
    {
    }

    private WorkloadToken(
        Guid id,
        Guid instanceId,
        string tokenHash,
        string prefix,
        DateTimeOffset createdAtUtc,
        DateTimeOffset? expiresAtUtc,
        DateTimeOffset? revokedAtUtc)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Token id is required.", nameof(id)) : id;
        InstanceId = instanceId == Guid.Empty
            ? throw new ArgumentException("Workload instance id is required.", nameof(instanceId))
            : instanceId;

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

        if (expiresAtUtc.HasValue && expiresAtUtc.Value <= createdAtUtc)
        {
            throw new ArgumentException("ExpiresAtUtc must be after CreatedAtUtc.", nameof(expiresAtUtc));
        }

        CreatedAtUtc = createdAtUtc;
        ExpiresAtUtc = expiresAtUtc;
        RevokedAtUtc = revokedAtUtc;
    }

    public static WorkloadToken Create(
        Guid id,
        Guid instanceId,
        string tokenHash,
        string prefix,
        DateTimeOffset createdAtUtc,
        DateTimeOffset? expiresAtUtc = null,
        DateTimeOffset? revokedAtUtc = null)
    {
        return new WorkloadToken(id, instanceId, tokenHash, prefix, createdAtUtc, expiresAtUtc, revokedAtUtc);
    }

    public Guid Id { get; private set; }

    public Guid InstanceId { get; private set; }

    public string TokenHash { get; private set; } = null!;

    public string Prefix { get; private set; } = null!;

    public DateTimeOffset CreatedAtUtc { get; private set; }

    public DateTimeOffset? ExpiresAtUtc { get; private set; }

    public DateTimeOffset? RevokedAtUtc { get; private set; }

    public bool IsRevoked => RevokedAtUtc is not null;

    public bool IsExpired(DateTimeOffset utcNow) => ExpiresAtUtc.HasValue && ExpiresAtUtc.Value <= utcNow;

    public bool IsActive(DateTimeOffset utcNow) => !IsRevoked && !IsExpired(utcNow);

    public void Revoke(DateTimeOffset revokedAtUtc)
    {
        RevokedAtUtc ??= revokedAtUtc;
    }

    public bool IsNearExpiry(DateTimeOffset utcNow, TimeSpan window)
    {
        if (!IsActive(utcNow) || !ExpiresAtUtc.HasValue)
        {
            return false;
        }

        return ExpiresAtUtc.Value - utcNow <= window;
    }

    private static string NormalizeRequired(string value, string paramName)
    {
        return string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("Value is required.", paramName)
            : value.Trim();
    }
}
