namespace Reeve.Domain.Entities;

public sealed class RepositoryCredential
{
    private RepositoryCredential()
    {
    }

    public RepositoryCredential(
        Guid id,
        string host,
        string label,
        string encryptedToken,
        Guid createdByUserId,
        DateTimeOffset createdAtUtc)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Credential id is required.", nameof(id)) : id;
        Host = NormalizeHost(host);
        Label = NormalizeRequired(label, nameof(label));
        EncryptedToken = NormalizeRequired(encryptedToken, nameof(encryptedToken));
        CreatedByUserId = createdByUserId == Guid.Empty ? throw new ArgumentException("Creator user id is required.", nameof(createdByUserId)) : createdByUserId;
        CreatedAtUtc = createdAtUtc;
    }

    public Guid Id { get; private set; }

    public string Host { get; private set; } = null!;

    public string Label { get; private set; } = null!;

    public string EncryptedToken { get; private set; } = null!;

    public Guid CreatedByUserId { get; private set; }

    public DateTimeOffset CreatedAtUtc { get; private set; }

    private static string NormalizeHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
            throw new ArgumentException("Host is required.", nameof(host));
        return host.Trim().ToLowerInvariant();
    }

    private static string NormalizeRequired(string value, string paramName)
    {
        return string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("Value is required.", paramName)
            : value.Trim();
    }
}
