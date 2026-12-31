using System.Text.Json;

namespace Reeve.Domain.Entities;

public enum PluginRepositoryProvider
{
    GitHub = 0,
    Oci = 1,
    GitLab = 2,
}

public enum PluginSigningKeyState
{
    NotConfigured = 0,

    Proposed = 1,

    Pinned = 2,

    RotationProposed = 3,
}

public sealed class PluginRepository
{
    private PluginRepository()
    {
    }

    public PluginRepository(
        Guid id,
        string slug,
        string displayName,
        string? description,
        bool isEnabled,
        PluginRepositoryProvider provider,
        Guid createdByUserId,
        DateTimeOffset createdAtUtc,
        Guid? credentialId = null,
        Guid? ownerIndexId = null)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Repository id is required.", nameof(id)) : id;
        Slug = NormalizeRequired(slug, nameof(slug));
        DisplayName = NormalizeRequired(displayName, nameof(displayName));
        Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
        IsEnabled = isEnabled;
        Provider = provider;
        CredentialId = credentialId;
        OwnerIndexId = ownerIndexId;
        CreatedByUserId = createdByUserId == Guid.Empty ? throw new ArgumentException("Creator user id is required.", nameof(createdByUserId)) : createdByUserId;
        CreatedAtUtc = createdAtUtc;
    }

    public Guid Id { get; private set; }

    public string Slug { get; private set; } = null!;

    public string DisplayName { get; private set; } = null!;

    public string? Description { get; private set; }

    public bool IsEnabled { get; private set; }

    public PluginRepositoryProvider Provider { get; private set; }

    public Guid? CredentialId { get; private set; }

    public void SetCredential(Guid? credentialId) => CredentialId = credentialId;

    public Guid? OwnerIndexId { get; private set; }

    public bool OwnerIndexAdopted { get; private set; }

    public void SetOwnerIndex(Guid? ownerIndexId, bool adopted = false)
    {
        OwnerIndexId = ownerIndexId;
        OwnerIndexAdopted = ownerIndexId is not null && adopted;
    }

    public DateTimeOffset? LastSyncedAtUtc { get; private set; }

    public string? LastSyncError { get; private set; }

    public Guid CreatedByUserId { get; private set; }

    public DateTimeOffset CreatedAtUtc { get; private set; }

    public string? PublicKeyMlDsa65 { get; private set; }

    public string? SignedByIdentifier { get; private set; }

    public void SetSigningKey(string? publicKeyMlDsa65, string? signedByIdentifier)
    {
        PublicKeyMlDsa65 = string.IsNullOrWhiteSpace(publicKeyMlDsa65) ? null : publicKeyMlDsa65.Trim();
        SignedByIdentifier = string.IsNullOrWhiteSpace(signedByIdentifier) ? null : signedByIdentifier.Trim();
    }

    public string? ProposedPublicKeyMlDsa65 { get; private set; }

    public string? ProposedSignedByIdentifier { get; private set; }

    public Guid? ProposedByIndexId { get; private set; }

    public DateTimeOffset? ProposedAtUtc { get; private set; }

    public void SetProposedSigningKey(
        string? publicKeyMlDsa65,
        string? signedByIdentifier,
        Guid? proposedByIndexId,
        DateTimeOffset? proposedAtUtc)
    {
        ProposedPublicKeyMlDsa65 = string.IsNullOrWhiteSpace(publicKeyMlDsa65) ? null : publicKeyMlDsa65.Trim();
        ProposedSignedByIdentifier = string.IsNullOrWhiteSpace(signedByIdentifier) ? null : signedByIdentifier.Trim();

        ProposedByIndexId = ProposedPublicKeyMlDsa65 is null ? null : proposedByIndexId;
        ProposedAtUtc = ProposedPublicKeyMlDsa65 is null ? null : proposedAtUtc;
    }

    public PluginSigningKeyState SigningKeyState => (PublicKeyMlDsa65, ProposedPublicKeyMlDsa65) switch
    {
        (null, null) => PluginSigningKeyState.NotConfigured,
        (null, not null) => PluginSigningKeyState.Proposed,
        (not null, null) => PluginSigningKeyState.Pinned,
        _ => string.Equals(PublicKeyMlDsa65, ProposedPublicKeyMlDsa65, StringComparison.Ordinal)
            ? PluginSigningKeyState.Pinned
            : PluginSigningKeyState.RotationProposed,
    };

    public void MarkSyncSuccess(DateTimeOffset syncedAtUtc)
    {
        LastSyncedAtUtc = syncedAtUtc;
        LastSyncError = null;
    }

    public void MarkSyncError(string error, DateTimeOffset syncedAtUtc)
    {
        LastSyncedAtUtc = syncedAtUtc;
        LastSyncError = string.IsNullOrWhiteSpace(error)
            ? "unknown error"
            : BoundedText.Cap(error, 2000);
    }

    public void SetEnabled(bool enabled)
    {
        IsEnabled = enabled;
    }

    public void UpdateDisplay(string displayName, string? description)
    {
        DisplayName = NormalizeRequired(displayName, nameof(displayName));
        Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
    }

    private static string NormalizeRequired(string value, string paramName)
    {
        return string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("Value is required.", paramName)
            : value.Trim();
    }
}

public sealed class PluginRepositoryRelease
{
    private PluginRepositoryRelease()
    {
    }

    public PluginRepositoryRelease(
        Guid id,
        Guid repositoryId,
        string version,
        DateTimeOffset releasedAtUtc,
        string manifestJson,
        string assetDownloadUrl,
        string sha256,
        bool isYanked,
        DateTimeOffset createdAtUtc)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Release id is required.", nameof(id)) : id;
        RepositoryId = repositoryId == Guid.Empty ? throw new ArgumentException("Repository id is required.", nameof(repositoryId)) : repositoryId;
        Version = NormalizeRequired(version, nameof(version));
        ReleasedAtUtc = releasedAtUtc;
        ManifestJson = NormalizeRequired(manifestJson, nameof(manifestJson));
        AssetDownloadUrl = NormalizeRequired(assetDownloadUrl, nameof(assetDownloadUrl));
        Sha256 = NormalizeSha256(sha256);
        IsYanked = isYanked;
        CreatedAtUtc = createdAtUtc;
    }

    public Guid Id { get; private set; }

    public Guid RepositoryId { get; private set; }

    public PluginRepository Repository { get; private set; } = null!;

    public string Version { get; private set; } = null!;

    public DateTimeOffset ReleasedAtUtc { get; private set; }

    public string ManifestJson { get; private set; } = null!;

    public string AssetDownloadUrl { get; private set; } = null!;

    public string Sha256 { get; private set; } = null!;

    public bool IsYanked { get; private set; }

    public Guid? YankedByIndexId { get; private set; }

    public bool YankedForAllVersions { get; private set; }

    public DateTimeOffset CreatedAtUtc { get; private set; }

    public void SetIndexYank(Guid? indexId, bool allVersions)
    {
        YankedByIndexId = indexId;
        YankedForAllVersions = indexId is not null && allVersions;
        IsYanked = indexId is not null;
    }

    public void Update(string manifestJson, string assetDownloadUrl, string sha256, DateTimeOffset releasedAtUtc, bool isYanked)
    {
        var offered = NormalizeRequired(manifestJson, nameof(manifestJson));
        if (!HasManifestDocument(offered)) ManifestJson = offered;
        AssetDownloadUrl = NormalizeRequired(assetDownloadUrl, nameof(assetDownloadUrl));
        Sha256 = NormalizeSha256(sha256);
        ReleasedAtUtc = releasedAtUtc;
        IsYanked = isYanked;
    }

    public bool HasManifestDocument(string manifestJson) =>
        JsonElement.DeepEquals(JsonElement.Parse(ManifestJson), JsonElement.Parse(manifestJson));

    private static string NormalizeRequired(string value, string paramName)
    {
        return string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("Value is required.", paramName)
            : value.Trim();
    }

    private static string NormalizeSha256(string sha256)
    {
        if (string.IsNullOrWhiteSpace(sha256))
            throw new ArgumentException("sha256 is required.", nameof(sha256));
        var trimmed = sha256.Trim();
        if (trimmed.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed["sha256:".Length..];
        return trimmed.ToLowerInvariant();
    }
}
