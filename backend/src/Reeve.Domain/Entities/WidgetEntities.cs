namespace Reeve.Domain.Entities;

public enum WidgetTrustLevel { Verified = 0, Community = 1, Local = 2 }
public enum WidgetSyncStatus { Success = 0, Error = 1, InProgress = 2 }

public enum WidgetRepositoryProvider { Oci = 1, Release = 2 }

public sealed class WidgetRepository
{
    private WidgetRepository()
    {
    }

    public WidgetRepository(Guid id, string name, string url, string branch, string path,
        string? rawUrlTemplate, bool enabled, WidgetTrustLevel trustLevel,
        Guid createdByUserId, DateTimeOffset createdUtc,
        RepositoryStrategy strategy = RepositoryStrategy.Branch, string? @ref = null,
        Guid? credentialId = null, WidgetRepositoryProvider provider = WidgetRepositoryProvider.Oci,
        Guid? ownerIndexId = null)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Repository id is required.", nameof(id)) : id;
        Name = string.IsNullOrWhiteSpace(name) ? throw new ArgumentException("Name is required.", nameof(name)) : name.Trim();
        Url = string.IsNullOrWhiteSpace(url) ? throw new ArgumentException("Url is required.", nameof(url)) : url.Trim();
        Branch = string.IsNullOrWhiteSpace(branch) ? "main" : branch.Trim();
        Path = string.IsNullOrWhiteSpace(path) ? "/" : path.Trim();
        RawUrlTemplate = string.IsNullOrWhiteSpace(rawUrlTemplate) ? null : rawUrlTemplate.Trim();
        Enabled = enabled;
        TrustLevel = trustLevel;
        Strategy = strategy;
        Ref = string.IsNullOrWhiteSpace(@ref) ? null : @ref.Trim();
        CredentialId = credentialId;
        Provider = provider;
        CreatedByUserId = createdByUserId == Guid.Empty ? throw new ArgumentException("Creator user id is required.", nameof(createdByUserId)) : createdByUserId;
        CreatedUtc = createdUtc;
        LastSyncStatus = WidgetSyncStatus.Success;
        OwnerIndexId = ownerIndexId;
    }

    public Guid Id { get; private set; }

    public string Name { get; private set; } = null!;

    public string Url { get; private set; } = null!;

    public string Branch { get; private set; } = "main";

    public string Path { get; private set; } = "/";

    public string? RawUrlTemplate { get; private set; }

    public RepositoryStrategy Strategy { get; private set; } = RepositoryStrategy.Branch;

    public string? Ref { get; private set; }

    public string EffectiveRef => Strategy == RepositoryStrategy.Branch || string.IsNullOrWhiteSpace(Ref) ? Branch : Ref;

    public Guid? CredentialId { get; private set; }

    public WidgetRepositoryProvider Provider { get; private set; }

    public DateTimeOffset? LastFetchedUtc { get; private set; }

    public string? LastCommitSha { get; private set; }

    public WidgetSyncStatus LastSyncStatus { get; private set; }

    public string? LastSyncError { get; private set; }

    public bool Enabled { get; private set; }

    public WidgetTrustLevel TrustLevel { get; private set; }

    public Guid CreatedByUserId { get; private set; }

    public DateTimeOffset CreatedUtc { get; private set; }

    public Guid? OwnerIndexId { get; private set; }

    public bool OwnerIndexAdopted { get; private set; }

    public void SetOwnerIndex(Guid? indexId, bool adopted = false)
    {
        OwnerIndexId = indexId;
        OwnerIndexAdopted = indexId.HasValue && adopted;
    }

    public void SetEnabled(bool enabled) => Enabled = enabled;

    public void UpdateSettings(string? name, string? branch, string? path, string? rawUrlTemplate, bool? enabled,
        RepositoryStrategy? strategy = null, string? @ref = null)
    {
        if (!string.IsNullOrWhiteSpace(name))
            Name = name.Trim();
        if (!string.IsNullOrWhiteSpace(branch))
            Branch = branch.Trim();
        if (path != null)
            Path = string.IsNullOrWhiteSpace(path) ? "/" : path.Trim();
        if (rawUrlTemplate != null)
            RawUrlTemplate = string.IsNullOrWhiteSpace(rawUrlTemplate) ? null : rawUrlTemplate.Trim();
        if (enabled.HasValue)
            Enabled = enabled.Value;
        if (strategy.HasValue)
            Strategy = strategy.Value;
        if (@ref != null)
            Ref = string.IsNullOrWhiteSpace(@ref) ? null : @ref.Trim();
    }

    public void SetCredential(Guid? credentialId) => CredentialId = credentialId;

    public void SetTrustLevel(WidgetTrustLevel trustLevel) => TrustLevel = trustLevel;

    public void MarkSyncInProgress()
    {
        LastSyncStatus = WidgetSyncStatus.InProgress;
        LastSyncError = null;
    }

    public void MarkSyncSuccess(string? commitSha)
    {
        LastSyncStatus = WidgetSyncStatus.Success;
        LastSyncError = null;
        LastCommitSha = commitSha;
        LastFetchedUtc = DateTimeOffset.UtcNow;
    }

    public void MarkSyncError(string error)
    {
        LastSyncStatus = WidgetSyncStatus.Error;
        LastSyncError = string.IsNullOrWhiteSpace(error) ? null : error.Length > 2000 ? error[..2000] : error;
        LastFetchedUtc = DateTimeOffset.UtcNow;
    }
}

public sealed class WidgetCacheEntry
{
    private WidgetCacheEntry()
    {
    }

    public WidgetCacheEntry(Guid id, Guid repositoryId, string widgetId, string version,
        string checksum, bool isTampered, DateTimeOffset fetchedUtc)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Entry id is required.", nameof(id)) : id;
        RepositoryId = repositoryId;
        WidgetId = widgetId ?? throw new ArgumentNullException(nameof(widgetId));
        Version = version ?? throw new ArgumentNullException(nameof(version));
        Checksum = checksum ?? throw new ArgumentNullException(nameof(checksum));
        IsTampered = isTampered;
        FetchedUtc = fetchedUtc;
    }

    public Guid Id { get; private set; }

    public Guid RepositoryId { get; private set; }

    public string WidgetId { get; private set; } = null!;

    public string Version { get; private set; } = null!;

    public string Checksum { get; private set; } = null!;

    public bool IsTampered { get; private set; }

    public DateTimeOffset FetchedUtc { get; private set; }

    public WidgetRepository Repository { get; private set; } = null!;

    public string ManifestKey => $"{RepositoryId}/{WidgetId}/manifest";

    public string ContentKey => $"{RepositoryId}/{WidgetId}/content";

    public string CacheFileKeyPrefix => $"{RepositoryId}/{WidgetId}/cache-files/";

    public void Update(string version, string checksum, bool isTampered, DateTimeOffset fetchedUtc)
    {
        Version = version;
        Checksum = checksum;
        IsTampered = isTampered;
        FetchedUtc = fetchedUtc;
    }
}

public sealed class WidgetInstallation
{
    private WidgetInstallation()
    {
    }

    public WidgetInstallation(Guid id, Guid repositoryId, string widgetId,
        string installedVersion, string? pinnedToVersion, DateTimeOffset installedUtc, Guid installedByUserId)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Installation id is required.", nameof(id)) : id;
        RepositoryId = repositoryId;
        WidgetId = widgetId ?? throw new ArgumentNullException(nameof(widgetId));
        InstalledVersion = installedVersion ?? throw new ArgumentNullException(nameof(installedVersion));
        PinnedToVersion = pinnedToVersion;
        InstalledUtc = installedUtc;
        InstalledByUserId = installedByUserId;
    }

    public Guid Id { get; private set; }

    public Guid RepositoryId { get; private set; }

    public string WidgetId { get; private set; } = null!;

    public string InstalledVersion { get; private set; } = null!;

    public string? PinnedToVersion { get; private set; }

    public DateTimeOffset InstalledUtc { get; private set; }

    public Guid InstalledByUserId { get; private set; }

    public WidgetRepository Repository { get; private set; } = null!;

    public void UpdateTo(string version)
    {
        InstalledVersion = version ?? throw new ArgumentNullException(nameof(version));
    }

    public static string InstallationFileKey(Guid installationId, string fileName) =>
        $"{installationId}/files/{fileName}";

    public static string InstallationManifestKey(Guid installationId) => $"{installationId}/manifest";

    public static string InstallationContentKey(Guid installationId) => $"{installationId}/content";

    public static string InstallationKeyPrefix(Guid installationId) => $"{installationId}/";
}
