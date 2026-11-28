namespace Reeve.Domain.Entities;

public enum BlueprintTrustLevel { Verified = 0, Community = 1, Local = 2 }
public enum BlueprintSyncStatus { Success = 0, Error = 1, InProgress = 2 }
public enum BlueprintInstallationStatus { Active = 0, BindingError = 1, Disabled = 2 }

public sealed class BlueprintInstall
{
    private BlueprintInstall()
    {
    }

    public BlueprintInstall(
        Guid id,
        Guid repositoryId,
        string blueprintSlug,
        string version,
        DateTimeOffset installedAtUtc,
        Guid installedByUserId)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Id is required.", nameof(id)) : id;
        RepositoryId = repositoryId;
        BlueprintSlug = string.IsNullOrWhiteSpace(blueprintSlug)
            ? throw new ArgumentException("BlueprintSlug is required.", nameof(blueprintSlug))
            : blueprintSlug;
        Version = string.IsNullOrWhiteSpace(version)
            ? throw new ArgumentException("Version is required.", nameof(version))
            : version;
        InstalledAtUtc = installedAtUtc;
        InstalledByUserId = installedByUserId;
        IsDeleted = false;
    }

    public Guid Id { get; private set; }

    public Guid RepositoryId { get; private set; }

    public string BlueprintSlug { get; private set; } = null!;

    public string Version { get; private set; } = null!;

    public DateTimeOffset InstalledAtUtc { get; private set; }

    public Guid InstalledByUserId { get; private set; }

    public bool IsDeleted { get; private set; }

    public DateTimeOffset? DeletedAtUtc { get; private set; }

    public BlueprintRepository Repository { get; private set; } = null!;

    public void SoftDelete(DateTimeOffset deletedAtUtc)
    {
        IsDeleted = true;
        DeletedAtUtc = deletedAtUtc;
    }

    public string ObjectStorageKey => $"{RepositoryId}/{BlueprintSlug}/{Id}";
}

public sealed class BlueprintRepositoryReleaseStaging
{
    private BlueprintRepositoryReleaseStaging()
    {
    }

    public BlueprintRepositoryReleaseStaging(
        Guid id,
        Guid repositoryId,
        string blueprintId,
        string version,
        string checksum,
        bool isTampered,
        DateTimeOffset fetchedUtc)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Id is required.", nameof(id)) : id;
        RepositoryId = repositoryId;
        BlueprintId = blueprintId ?? throw new ArgumentNullException(nameof(blueprintId));
        Version = version ?? throw new ArgumentNullException(nameof(version));
        Checksum = checksum ?? throw new ArgumentNullException(nameof(checksum));
        IsTampered = isTampered;
        FetchedUtc = fetchedUtc;
    }

    public Guid Id { get; private set; }

    public Guid RepositoryId { get; private set; }

    public string BlueprintId { get; private set; } = null!;

    public string Version { get; private set; } = null!;

    public string Checksum { get; private set; } = null!;

    public bool IsTampered { get; private set; }

    public DateTimeOffset FetchedUtc { get; private set; }

    public BlueprintRepository Repository { get; private set; } = null!;

    public string StagingManifestKey => $"staging/{RepositoryId}/{BlueprintId}/manifest";

    public string StagingContentKey => $"staging/{RepositoryId}/{BlueprintId}/content";
}

public sealed class BlueprintRepository
{
    private BlueprintRepository()
    {
    }

    public BlueprintRepository(Guid id, string name, string url, string branch, string path,
        string? rawUrlTemplate, bool enabled, BlueprintTrustLevel trustLevel,
        Guid createdByUserId, DateTimeOffset createdUtc,
        RepositoryStrategy strategy = RepositoryStrategy.Branch, string? @ref = null,
        Guid? credentialId = null, Guid? ownerIndexId = null)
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
        OwnerIndexId = ownerIndexId;
        CreatedByUserId = createdByUserId == Guid.Empty ? throw new ArgumentException("Creator user id is required.", nameof(createdByUserId)) : createdByUserId;
        CreatedUtc = createdUtc;
        LastSyncStatus = BlueprintSyncStatus.Success;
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

    public DateTimeOffset? LastFetchedUtc { get; private set; }

    public string? LastCommitSha { get; private set; }

    public BlueprintSyncStatus LastSyncStatus { get; private set; }

    public string? LastSyncError { get; private set; }

    public bool Enabled { get; private set; }

    public BlueprintTrustLevel TrustLevel { get; private set; }

    public Guid CreatedByUserId { get; private set; }

    public DateTimeOffset CreatedUtc { get; private set; }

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

    public void SetTrustLevel(BlueprintTrustLevel trustLevel) => TrustLevel = trustLevel;

    public Guid? OwnerIndexId { get; private set; }

    public bool OwnerIndexAdopted { get; private set; }

    public void SetOwnerIndex(Guid? ownerIndexId, bool adopted = false)
    {
        OwnerIndexId = ownerIndexId;
        OwnerIndexAdopted = ownerIndexId is null ? false : adopted;
    }

    public void MarkSyncInProgress()
    {
        LastSyncStatus = BlueprintSyncStatus.InProgress;
        LastSyncError = null;
    }

    public void MarkSyncSuccess(string? commitSha)
    {
        LastSyncStatus = BlueprintSyncStatus.Success;
        LastSyncError = null;
        LastCommitSha = commitSha;
        LastFetchedUtc = DateTimeOffset.UtcNow;
    }

    public void MarkSyncError(string error)
    {
        LastSyncStatus = BlueprintSyncStatus.Error;
        LastSyncError = string.IsNullOrWhiteSpace(error) ? null : error.Length > 2000 ? error[..2000] : error;
        LastFetchedUtc = DateTimeOffset.UtcNow;
    }
}

public sealed class BlueprintCacheEntry
{
    private BlueprintCacheEntry()
    {
    }

    public BlueprintCacheEntry(Guid id, Guid repositoryId, string blueprintId, string version,
        string checksum, bool isTampered, DateTimeOffset fetchedUtc)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Entry id is required.", nameof(id)) : id;
        RepositoryId = repositoryId;
        BlueprintId = blueprintId ?? throw new ArgumentNullException(nameof(blueprintId));
        Version = version ?? throw new ArgumentNullException(nameof(version));
        Checksum = checksum ?? throw new ArgumentNullException(nameof(checksum));
        IsTampered = isTampered;
        FetchedUtc = fetchedUtc;
    }

    public Guid Id { get; private set; }

    public Guid RepositoryId { get; private set; }

    public string BlueprintId { get; private set; } = null!;

    public string Version { get; private set; } = null!;

    public string Checksum { get; private set; } = null!;

    public bool IsTampered { get; private set; }

    public DateTimeOffset FetchedUtc { get; private set; }

    public BlueprintRepository Repository { get; private set; } = null!;

    public string ManifestKey => $"{RepositoryId}/{BlueprintId}/manifest";

    public string ContentKey => $"{RepositoryId}/{BlueprintId}/content";

    public void Update(string version, string checksum, bool isTampered, DateTimeOffset fetchedUtc)
    {
        Version = version;
        Checksum = checksum;
        IsTampered = isTampered;
        FetchedUtc = fetchedUtc;
    }
}

public sealed class BlueprintInstallation
{
    private BlueprintInstallation()
    {
    }

    public BlueprintInstallation(Guid id, Guid workflowId, Guid repositoryId, string blueprintId,
        string installedVersion, string? pinnedToVersion, DateTimeOffset installedUtc, Guid installedByUserId,
        string inputBindingsJson = "{}", BlueprintInstallationStatus status = BlueprintInstallationStatus.Active)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Installation id is required.", nameof(id)) : id;
        WorkflowId = workflowId;
        RepositoryId = repositoryId;
        BlueprintId = blueprintId ?? throw new ArgumentNullException(nameof(blueprintId));
        InstalledVersion = installedVersion ?? throw new ArgumentNullException(nameof(installedVersion));
        SourceVersion = installedVersion;
        PinnedToVersion = pinnedToVersion;
        InstalledUtc = installedUtc;
        InstalledByUserId = installedByUserId;
        InputBindingsJson = string.IsNullOrWhiteSpace(inputBindingsJson) ? "{}" : inputBindingsJson;
        Status = status;
    }

    public Guid Id { get; private set; }

    public Guid WorkflowId { get; private set; }

    public Guid RepositoryId { get; private set; }

    public string BlueprintId { get; private set; } = null!;

    public string InstalledVersion { get; private set; } = null!;

    public string SourceVersion { get; private set; } = null!;

    public string? PinnedToVersion { get; private set; }

    public DateTimeOffset InstalledUtc { get; private set; }

    public Guid InstalledByUserId { get; private set; }

    public string InputBindingsJson { get; private set; } = "{}";

    public BlueprintInstallationStatus Status { get; private set; } = BlueprintInstallationStatus.Active;

    public bool WorkflowSwitchedOffByBindingError { get; private set; }

    public void UpdateBindings(string inputBindingsJson, string sourceVersion)
    {
        InputBindingsJson = string.IsNullOrWhiteSpace(inputBindingsJson) ? "{}" : inputBindingsJson;
        SourceVersion = sourceVersion;
        InstalledVersion = sourceVersion;
        Status = BlueprintInstallationStatus.Active;
        WorkflowSwitchedOffByBindingError = false;
    }

    public void MarkBindingError(bool switchedWorkflowOff)
    {
        Status = BlueprintInstallationStatus.BindingError;
        WorkflowSwitchedOffByBindingError = switchedWorkflowOff;
    }

    public void Disable()
    {
        Status = BlueprintInstallationStatus.Disabled;
    }
}
