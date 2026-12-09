using System.Text.Json;
using Reeve.Domain.Serialization;

namespace Reeve.Domain.Entities;

public sealed class UserWebAuthnCredential
{
    private string transportsJson = "[]";

    private UserWebAuthnCredential()
    {
    }

    private UserWebAuthnCredential(
        Guid id,
        Guid userId,
        byte[] credentialId,
        byte[] publicKey,
        long signCount,
        Guid? aaGuid,
        IReadOnlyList<string> transports,
        string friendlyName,
        string attestationFormat,
        bool userVerified,
        DateTimeOffset createdAtUtc)
    {
        if (id == Guid.Empty) throw new ArgumentException("Credential id is required.", nameof(id));
        if (userId == Guid.Empty) throw new ArgumentException("User id is required.", nameof(userId));
        if (credentialId is null || credentialId.Length == 0) throw new ArgumentException("CredentialId is required.", nameof(credentialId));
        if (publicKey is null || publicKey.Length == 0) throw new ArgumentException("PublicKey is required.", nameof(publicKey));
        if (string.IsNullOrWhiteSpace(friendlyName)) throw new ArgumentException("FriendlyName is required.", nameof(friendlyName));
        if (friendlyName.Length > 100) throw new ArgumentException("FriendlyName must be at most 100 characters.", nameof(friendlyName));

        Id = id;
        UserId = userId;
        CredentialId = credentialId;
        PublicKey = publicKey;
        SignCount = signCount;
        AaGuid = aaGuid;
        SetTransports(transports);
        FriendlyName = friendlyName;
        AttestationFormat = attestationFormat ?? "none";
        UserVerified = userVerified;
        CreatedAtUtc = createdAtUtc;
    }

    public Guid Id { get; private set; }

    public Guid UserId { get; private set; }

    public User User { get; private set; } = null!;

    public byte[] CredentialId { get; private set; } = null!;

    public byte[] PublicKey { get; private set; } = null!;

    public long SignCount { get; private set; }

    public Guid? AaGuid { get; private set; }

    public string TransportsJson
    {
        get => transportsJson;
        private set => transportsJson = value ?? "[]";
    }

    public string FriendlyName { get; private set; } = null!;

    public string AttestationFormat { get; private set; } = "none";

    public bool UserVerified { get; private set; }

    public DateTimeOffset CreatedAtUtc { get; private set; }

    public DateTimeOffset? LastUsedAtUtc { get; private set; }

    public DateTimeOffset? RevokedAtUtc { get; private set; }

    public bool IsRevoked => RevokedAtUtc.HasValue;

    public IReadOnlyList<string> GetTransports()
    {
        try
        {
            return JsonSerializer.Deserialize(transportsJson, StoredJsonContext.Default.ListString) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private void SetTransports(IReadOnlyList<string> transports)
    {
        transportsJson = JsonSerializer.Serialize(transports ?? [], StoredJsonContext.Default.IReadOnlyListString);
    }

    public static UserWebAuthnCredential Create(
        Guid id,
        Guid userId,
        byte[] credentialId,
        byte[] publicKey,
        long signCount,
        Guid? aaGuid,
        IReadOnlyList<string> transports,
        string friendlyName,
        string attestationFormat,
        bool userVerified,
        DateTimeOffset createdAtUtc)
    {
        return new UserWebAuthnCredential(
            id,
            userId,
            credentialId,
            publicKey,
            signCount,
            aaGuid,
            transports,
            friendlyName,
            attestationFormat,
            userVerified,
            createdAtUtc);
    }

    public void RecordAssertion(long newSignCount, bool userVerified, DateTimeOffset usedAtUtc)
    {
        SignCount = newSignCount;
        UserVerified = userVerified;
        LastUsedAtUtc = usedAtUtc;
    }

    public void Revoke(DateTimeOffset revokedAtUtc)
    {
        if (RevokedAtUtc.HasValue)
        {
            return;
        }

        RevokedAtUtc = revokedAtUtc;
    }

    public void Rename(string newFriendlyName)
    {
        if (string.IsNullOrWhiteSpace(newFriendlyName)) throw new ArgumentException("FriendlyName is required.", nameof(newFriendlyName));
        if (newFriendlyName.Length > 100) throw new ArgumentException("FriendlyName must be at most 100 characters.", nameof(newFriendlyName));
        FriendlyName = newFriendlyName;
    }
}
