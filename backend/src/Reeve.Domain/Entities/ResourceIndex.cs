namespace Reeve.Domain.Entities;

public sealed class ResourceIndex
{
    private ResourceIndex()
    {
    }

    public ResourceIndex(
        Guid id,
        string name,
        string url,
        string branch,
        int priority,
        Guid? credentialId,
        Guid createdByUserId,
        DateTimeOffset createdAtUtc)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Index id is required.", nameof(id)) : id;
        Name = NormalizeRequired(name, nameof(name));
        Url = NormalizeRequired(url, nameof(url));
        Branch = string.IsNullOrWhiteSpace(branch) ? "main" : branch.Trim();
        Priority = priority;
        CredentialId = credentialId;
        Enabled = true;
        CreatedByUserId = createdByUserId == Guid.Empty ? throw new ArgumentException("Creator user id is required.", nameof(createdByUserId)) : createdByUserId;
        CreatedAtUtc = createdAtUtc;
    }

    public Guid Id { get; private set; }
    public string Name { get; private set; } = null!;
    public string Url { get; private set; } = null!;
    public string Branch { get; private set; } = null!;
    public int Priority { get; private set; }
    public Guid? CredentialId { get; private set; }
    public bool Enabled { get; private set; }

    public string? ETag { get; private set; }
    public DateTimeOffset? LastGeneratedAtUtc { get; private set; }
    public DateTimeOffset? LastSyncedAtUtc { get; private set; }
    public string? LastSyncError { get; private set; }

    public Guid CreatedByUserId { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }

    public void UpdateSettings(string name, int priority, Guid? credentialId, bool enabled)
    {
        Name = NormalizeRequired(name, nameof(name));
        Priority = priority;
        CredentialId = credentialId;
        Enabled = enabled;
    }

    public void SetCredential(Guid? credentialId) => CredentialId = credentialId;

    public string? PublisherPublicKeyMlDsa65 { get; private set; }

    public string? PublisherSignedByIdentifier { get; private set; }

    public void SetPublisherKey(string? publicKeyMlDsa65, string? signedByIdentifier)
    {
        PublisherPublicKeyMlDsa65 = string.IsNullOrWhiteSpace(publicKeyMlDsa65) ? null : publicKeyMlDsa65.Trim();
        PublisherSignedByIdentifier = PublisherPublicKeyMlDsa65 is null || string.IsNullOrWhiteSpace(signedByIdentifier)
            ? null
            : signedByIdentifier.Trim();
    }

    public void UpdateSource(string url, string branch)
    {
        Url = NormalizeRequired(url, nameof(url));
        Branch = string.IsNullOrWhiteSpace(branch) ? "main" : branch.Trim();
    }

    public void MarkSyncSuccess(string? etag, DateTimeOffset? generatedAtUtc, DateTimeOffset syncedAtUtc)
    {
        ETag = string.IsNullOrWhiteSpace(etag) ? ETag : etag;
        LastGeneratedAtUtc = generatedAtUtc ?? LastGeneratedAtUtc;
        LastSyncedAtUtc = syncedAtUtc;
        LastSyncError = null;
    }

    public void MarkSyncError(string error, DateTimeOffset syncedAtUtc)
    {
        LastSyncedAtUtc = syncedAtUtc;
        LastSyncError = string.IsNullOrWhiteSpace(error) ? "unknown error" : (error.Length > 2000 ? error[..2000] : error);
    }

    private static string NormalizeRequired(string value, string paramName)
        => string.IsNullOrWhiteSpace(value) ? throw new ArgumentException("Value is required.", paramName) : value.Trim();
}

public sealed class ResourceIndexEntry
{
    private ResourceIndexEntry()
    {
    }

    public ResourceIndexEntry(
        Guid id,
        Guid indexId,
        string resourceType,
        string resourceId,
        string? source,
        string? repo,
        string? @ref,
        string? version,
        string? digest,
        bool yanked,
        string? reason,
        DateTimeOffset fetchedAtUtc)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Entry id is required.", nameof(id)) : id;
        IndexId = indexId == Guid.Empty ? throw new ArgumentException("Index id is required.", nameof(indexId)) : indexId;
        ResourceType = NormalizeRequired(resourceType, nameof(resourceType)).ToLowerInvariant();
        ResourceId = NormalizeRequired(resourceId, nameof(resourceId));
        Source = source;
        Repo = repo;
        Ref = @ref;
        Version = version;
        Digest = digest;
        Yanked = yanked;
        Reason = reason;
        FetchedAtUtc = fetchedAtUtc;
    }

    public Guid Id { get; private set; }
    public Guid IndexId { get; private set; }
    public ResourceIndex Index { get; private set; } = null!;

    public string ResourceType { get; private set; } = null!;
    public string ResourceId { get; private set; } = null!;
    public string? Source { get; private set; }
    public string? Repo { get; private set; }
    public string? Ref { get; private set; }
    public string? Version { get; private set; }
    public string? Digest { get; private set; }
    public bool Yanked { get; private set; }
    public string? Reason { get; private set; }
    public DateTimeOffset FetchedAtUtc { get; private set; }

    private static string NormalizeRequired(string value, string paramName)
        => string.IsNullOrWhiteSpace(value) ? throw new ArgumentException("Value is required.", paramName) : value.Trim();
}
