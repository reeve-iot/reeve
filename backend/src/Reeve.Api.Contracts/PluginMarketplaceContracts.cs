using System.ComponentModel.DataAnnotations;
using Reeve.Contracts.Validation;

namespace Reeve.Contracts;

/// <summary>Informational deployment projection for a marketplace card, built by the host from the release's stored
/// manifest. Purely a TRANSPARENCY surface, never a block, filter or install gate.</summary>
public sealed record WorkloadDeploymentSummary(
    bool HasDeployment,
    IReadOnlyList<string> WorkloadKinds,
    IReadOnlyList<string> Privileges,
    bool HasUnsupportedPodPatch,
    bool? CrossRegistry);

/// <summary>Single marketplace search hit across every registered repository. <c>SignatureStatus</c> is
/// advisory, never an install gate; <c>Unverified</c> must not be reported as <c>Signed</c>.</summary>
public sealed record PluginMarketplaceItemDto(
    Guid RepositoryId,
    string Slug,
    string DisplayName,
    string LatestVersion,
    string SignatureStatus,
    IReadOnlyList<string> Capabilities,
    string? Author,
    string? ShortDescription,
    IReadOnlyList<string> ScreenshotUrls,
    string? IconUrl,
    int InstallCount,
    DateTimeOffset LastUpdatedUtc,
    bool IsInstalled,
    string Origin = "standalone",
    bool Yanked = false,
    WorkloadDeploymentSummary? Deployment = null,
    string? InstalledVersion = null,
    Guid? InstalledFromRepositoryId = null);

public sealed record PluginMarketplaceSearchResponse(
    IReadOnlyList<PluginMarketplaceItemDto> Items,
    int Page,
    int PageSize,
    int TotalCount,
    IReadOnlyList<string> AvailableAuthors);

public enum PluginMarketplaceSort
{
    Installs = 0,
    Updated = 1,
    Name = 2,
}

public sealed record PluginMarketplaceDetailDto(
    Guid RepositoryId,
    string Slug,
    string DisplayName,
    string? Author,
    string? Description,
    string? ReadmeUrl,
    string LatestVersion,
    string SignatureStatus,
    IReadOnlyList<string> Capabilities,
    IReadOnlyList<string> ScreenshotUrls,
    string? IconUrl,
    int InstallCount,
    DateTimeOffset LastUpdatedUtc,
    string ManifestJson,
    IReadOnlyList<PluginMarketplaceReleaseDto> Releases,
    IReadOnlyList<PluginMarketplaceInstanceDto> InstalledInstances,
    string AutoUpdateMode,
    bool IsInstalled,
    string? InstalledVersion,
    WorkloadDeploymentSummary? Deployment = null,
    PluginMarketplaceInstalledFromDto? InstalledFrom = null);

/// <summary>The plugin type is installed from another repository: installing it from this one is a source switch
/// that updates the existing instances in place.</summary>
public sealed record PluginMarketplaceInstalledFromDto(
    Guid RepositoryId,
    string Slug,
    string InstalledVersion,
    IReadOnlyList<PluginMarketplaceInstanceDto> Instances);

public sealed record PluginMarketplaceReleaseDto(
    string Version,
    DateTimeOffset ReleasedAtUtc,
    string? Changelog,
    int InstallCount);

public sealed record PluginMarketplaceInstanceDto(
    Guid PluginInstanceId,
    string DisplayName,
    bool IsEnabled,
    string? CurrentVersion);

public sealed record SetAutoUpdateModeRequest([StringLength(256)] [NoControlCharacters] string Mode);

public sealed record ResolveParkedAutoUpdateRequest([Required] [StringLength(128, MinimumLength = 1)] [NoControlCharacters] string Version);

public sealed record AutoUpdateSubscriptionDto(
    string PluginTypeId,
    string Mode,
    string BaselineVersion,
    DateTimeOffset? LastCheckedUtc,
    string? LastAppliedVersion,
    string? PendingApprovalVersion = null,
    IReadOnlyList<PluginUpdateAnomalyDto>? PendingApprovalAnomalies = null,
    DateTimeOffset? PendingApprovalDetectedUtc = null,
    bool PendingApprovalIsRefusalHold = false,
    bool PendingApprovalHoldCuredByUpgrade = false);
