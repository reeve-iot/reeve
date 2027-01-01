using System.ComponentModel.DataAnnotations;
using Reeve.Contracts.Validation;

namespace Reeve.Contracts;

public sealed record WidgetRepositoryDto(
    Guid Id,
    string Name,
    string Url,
    string Branch,
    string Path,
    string? RawUrlTemplate,
    DateTimeOffset? LastFetchedUtc,
    string? LastCommitSha,
    string LastSyncStatus,
    string? LastSyncError,
    bool Enabled,
    string TrustLevel,
    Guid CreatedByUserId,
    DateTimeOffset CreatedUtc,
    Guid? CredentialId = null,
    string Provider = "Oci")
{
    public Guid? OwnerIndexId { get; init; }
}

/// <param name="Provider">"Oci" (registry tar artifact) or "Release" (GitHub/GitLab release asset).</param>
public sealed record AddWidgetRepositoryRequest(
    [StringLength(200)] [NoControlCharacters] string Name,
    [StringLength(2048)] [NoControlCharacters] string Url,
    [StringLength(256)] [NoControlCharacters] string Branch,
    [StringLength(256)] [NoControlCharacters] string TrustLevel,
    Guid? CredentialId = null,
    [StringLength(256)] [NoControlCharacters] string Provider = "Oci");

public sealed record UpdateWidgetRepositoryRequest(
    [StringLength(200)] [NoControlCharacters] string? Name,
    [StringLength(256)] [NoControlCharacters] string? Branch,
    [StringLength(256)] [NoControlCharacters] string? Path,
    [StringLength(2048)] [NoControlCharacters] string? RawUrlTemplate,
    bool? Enabled);

public sealed record WidgetManifestEntry(
    string Id,
    string Name,
    string Version,
    string ManifestFile,
    IReadOnlyCollection<string> BundleFiles,
    string Checksum,
    IReadOnlyCollection<string>? Tags = null,
    string? Author = null,
    string? Description = null);

public sealed record WidgetSummaryDto(
    string WidgetId,
    Guid RepositoryId,
    string RepositoryName,
    string TrustLevel,
    string Name,
    string Version,
    IReadOnlyCollection<string> Tags,
    string? Author,
    string? Description,
    bool IsTampered,
    string? InstalledVersion,
    bool UpdateAvailable,
    bool Yanked = false,
    bool InstalledYanked = false)
{
    public WidgetSdkCompatibilityDto? SdkCompatibility { get; init; }
}

public sealed record WidgetDetailsDto(
    string WidgetId,
    Guid RepositoryId,
    string RepositoryName,
    string TrustLevel,
    string Name,
    string Version,
    IReadOnlyCollection<string> Tags,
    string? Author,
    string? Description,
    bool IsTampered,
    string? InstalledVersion,
    bool UpdateAvailable,
    string ManifestJson,
    bool Yanked = false,
    bool InstalledYanked = false)
{
    public WidgetSdkCompatibilityDto? SdkCompatibility { get; init; }
}

public sealed record WidgetInstallationDto(
    Guid Id,
    Guid RepositoryId,
    string WidgetId,
    string InstalledVersion,
    string? PinnedToVersion,
    DateTimeOffset InstalledUtc,
    Guid InstalledByUserId);

public sealed record WidgetUpdateAvailableDto(
    string WidgetId,
    Guid RepositoryId,
    string RepositoryName,
    string InstalledVersion,
    string LatestVersion);

/// <summary>Temporary preview session of one user. No installation row is written.</summary>
public sealed record WidgetPreviewSessionDto(
    Guid SessionId,
    Guid UserId,
    Guid RepositoryId,
    string WidgetId,
    DateTimeOffset CreatedUtc,
    DateTimeOffset ExpiresUtc);

/// <summary>Gallery list entry with category and install-count.</summary>
public sealed record WidgetGalleryItemDto(
    string WidgetId,
    Guid RepositoryId,
    string RepositoryName,
    string TrustLevel,
    string Name,
    string Version,
    IReadOnlyCollection<string> Tags,
    string? Author,
    string? Description,
    bool IsTampered,
    string? InstalledVersion,
    bool UpdateAvailable,
    string? Category,
    string? ScreenshotUrl,
    int InstallCount,
    DateTimeOffset FetchedUtc,
    string Origin = "standalone",
    bool Yanked = false,
    bool InstalledYanked = false)
{
    public WidgetSdkCompatibilityDto? SdkCompatibility { get; init; }
}

/// <summary>Widget gallery list result (server-side pagination).</summary>
public sealed record WidgetGalleryPageDto(
    IReadOnlyCollection<WidgetGalleryItemDto> Items,
    int TotalCount,
    int Page,
    int PageSize);

/// <summary>Widget detail including compatibility matrix.</summary>
public sealed record WidgetGalleryDetailDto(
    string WidgetId,
    Guid RepositoryId,
    string RepositoryName,
    string TrustLevel,
    string Name,
    string Version,
    IReadOnlyCollection<string> Tags,
    string? Author,
    string? Description,
    bool IsTampered,
    string? InstalledVersion,
    bool UpdateAvailable,
    string ManifestJson,
    string? Category,
    string? ScreenshotUrl,
    int InstallCount,
    DateTimeOffset FetchedUtc,
    string? MinBackendVersion,
    string? ChangelogUrl,
    string? SourceUrl,
    bool Yanked = false,
    bool InstalledYanked = false)
{
    public WidgetSdkCompatibilityDto? SdkCompatibility { get; init; }
}

/// <summary>Result of a single-installation update check.</summary>
public sealed record WidgetGalleryUpdateCheckDto(
    bool HasUpdate,
    string InstalledVersion,
    string LatestVersion,
    bool LatestYanked = false)
{
    public WidgetSdkCompatibilityDto? SdkCompatibility { get; init; }
}

/// <summary>Installed widget summary for the installed-widgets page.</summary>
public sealed record WidgetGalleryInstalledDto(
    Guid InstallationId,
    Guid RepositoryId,
    string RepositoryName,
    string WidgetId,
    string InstalledVersion,
    DateTimeOffset InstalledUtc,
    int DashboardReferenceCount,
    bool InstalledYanked = false)
{
    public WidgetSdkCompatibilityDto? SdkCompatibility { get; init; }
}

/// <summary>An installed widget a dashboard editor can place on a dashboard.</summary>
public sealed record InstalledWidgetChoiceDto(
    Guid InstallationId,
    Guid RepositoryId,
    string WidgetId,
    string DisplayName,
    string InstalledVersion)
{
    public WidgetSdkCompatibilityDto? SdkCompatibility { get; init; }
}

public sealed record WidgetSdkCompatibilityDto(
    bool Compatible,
    string? Reason,
    string? RequiredSdkVersion,
    string ProvidedSdkVersion,
    string? Message);

public sealed record InstalledWidgetCompatibilityDto(WidgetSdkCompatibilityDto? SdkCompatibility);

/// <summary>Filter parameters for gallery listing.</summary>
public sealed record WidgetGalleryFilterDto(
    string? Category,
    Guid? RepositoryId,
    string? CompatibilityStatus,
    string? Search,
    int Page,
    int PageSize);
