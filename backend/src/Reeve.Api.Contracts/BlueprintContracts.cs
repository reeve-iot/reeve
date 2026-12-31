using System.ComponentModel.DataAnnotations;
using Reeve.Contracts.Validation;

namespace Reeve.Contracts;

public sealed record BlueprintRepositoryDto(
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
    Guid? OwnerIndexId = null);

public sealed record AddBlueprintRepositoryRequest(
    [StringLength(200)] [NoControlCharacters] string Name,
    [StringLength(2048)] [NoControlCharacters] string Url,
    [StringLength(256)] [NoControlCharacters] string Branch,
    [StringLength(256)] [NoControlCharacters] string TrustLevel,
    [StringLength(2048)] [NoControlCharacters] string? RawUrlTemplate = null,
    Guid? CredentialId = null);

public sealed record UpdateBlueprintRepositoryRequest(
    [StringLength(200)] [NoControlCharacters] string? Name,
    [StringLength(256)] [NoControlCharacters] string? Branch,
    [StringLength(256)] [NoControlCharacters] string? Path,
    [StringLength(2048)] [NoControlCharacters] string? RawUrlTemplate,
    bool? Enabled);

public sealed record BlueprintManifestEntry(
    string Id,
    string Name,
    string Version,
    string File,
    string Checksum,
    IReadOnlyCollection<string> Tags,
    string? MinPlatformVersion,
    string? Author,
    string? Description,
    string? InputsSchemaJson = null);

public sealed record BlueprintSummaryDto(
    string BlueprintId,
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
    bool InstalledYanked = false);

public sealed record BlueprintDetailsDto(
    string BlueprintId,
    Guid RepositoryId,
    string RepositoryName,
    string TrustLevel,
    string Name,
    string Version,
    IReadOnlyCollection<string> Tags,
    string? MinPlatformVersion,
    string? Author,
    string? Description,
    bool IsTampered,
    string? InstalledVersion,
    bool UpdateAvailable,
    string? ContentJson,
    bool HasCSharpScriptNodes,
    IReadOnlyCollection<string> ScriptNodeIds,
    string? InputsSchemaJson = null,
    bool Yanked = false,
    bool InstalledYanked = false);

public sealed record InstallBlueprintWithInputsRequest(
    [StringLength(256)] [NoControlCharacters] string Version,
    IReadOnlyDictionary<string, object?>? InputBindings,
    [StringLength(200)] [NoControlCharacters] string? NewName,
    Guid? FolderId,
    bool ApproveScripts = false);

public sealed record RepairInstallationRequest(
    IReadOnlyDictionary<string, object?> InputBindings);

public sealed record UpdateBlueprintResult(
    bool RequiresNewBindings,
    IReadOnlyList<string> MissingInputNames,
    BlueprintInstallationDto? UpdatedInstallation);

public sealed record BlueprintInstallationDto(
    Guid Id,
    Guid WorkflowId,
    Guid RepositoryId,
    string BlueprintId,
    string InstalledVersion,
    string SourceVersion,
    string? PinnedToVersion,
    DateTimeOffset InstalledUtc,
    Guid InstalledByUserId,
    string InputBindingsJson,
    string Status);

public sealed record BindingErrorDto(
    string InputName,
    string ErrorCode,
    string? Detail);

public sealed record BlueprintInputDefinitionDto(
    string Name,
    string Label,
    string? Description,
    bool Required,
    object? Default,
    object Selector);

/// <summary>What an install did. The workflow is installed whether or not it published; the outcome and its members
/// read as <see cref="ImportedWorkflowPublication"/>'s do.</summary>
public sealed record InstallBlueprintResponse(
    Guid WorkflowId,
    string WorkflowName,
    bool RequiresScriptApproval,
    IReadOnlyCollection<string> ScriptNodeIds,
    WorkflowSaveOutcome Outcome,
    Guid? VersionId,
    int? VersionNumber,
    IReadOnlyList<CompilationDiagnosticResponse> Diagnostics) : IWorkflowSaveAnswer
{
    public bool VersionPublished => Outcome == WorkflowSaveOutcome.Published;
    public bool PublishDeferred => Outcome == WorkflowSaveOutcome.PublishDeferred;

    /// <summary>The secret entries the template carried that the install left out.</summary>
    public IReadOnlyList<DroppedWorkflowSecretResponse> DroppedSecrets { get; init; } = [];
}

public sealed record UpdateAvailableDto(
    string BlueprintId,
    Guid RepositoryId,
    string RepositoryName,
    string InstalledVersion,
    string LatestVersion,
    Guid WorkflowId,
    string WorkflowName);

/// <summary>All filters are optional and combined with AND semantics.</summary>
public sealed record BlueprintMarketplaceListRequest(
    [StringLength(256)] [NoControlCharacters] string? Category,
    Guid? RepoId,
    [StringLength(256)] [NoControlCharacters] string? Search,
    bool? HasRecentUpdates,
    int Page = 1,
    int? PageSize = null);

/// <summary>Single card in the marketplace gallery.</summary>
/// <param name="SourceDeepLinkUrl">Deep-link URL into the hosting repository (GitHub/GitLab). Null for generic git.</param>
public sealed record BlueprintMarketplaceItemDto(
    string BlueprintSlug,
    Guid RepositoryId,
    string RepositoryName,
    string Name,
    string? Description,
    string? Category,
    string Version,
    IReadOnlyCollection<string> Tags,
    string? Author,
    int InstallCount,
    DateTimeOffset LastUpdatedUtc,
    string? SourceDeepLinkUrl,
    string Origin = "standalone",
    bool Yanked = false);

/// <summary>Paginated result from <c>GET /api/blueprints/marketplace</c>.</summary>
public sealed record BlueprintMarketplaceListDto(
    IReadOnlyCollection<BlueprintMarketplaceItemDto> Items,
    int TotalCount,
    int Page,
    int PageSize);

/// <summary>Detailed view of one marketplace blueprint.</summary>
public sealed record BlueprintMarketplaceDetailDto(
    string BlueprintSlug,
    Guid RepositoryId,
    string RepositoryName,
    string Name,
    string? Description,
    string? Category,
    string Version,
    IReadOnlyCollection<string> Tags,
    string? Author,
    string? Changelog,
    int InstallCount,
    DateTimeOffset LastUpdatedUtc,
    string? SourceDeepLinkUrl,
    string? ContentJson,
    string? InputsSchemaJson,
    bool Yanked = false);

/// <summary>The cached release version plus the history of installed versions, for rollback.</summary>
public sealed record BlueprintVersionDto(
    string Version,
    DateTimeOffset? InstalledAtUtc,
    bool IsCurrentCached,
    bool IsInstalled,
    bool IsSoftDeleted,
    bool Yanked = false);

/// <summary>Request body for a blueprint rollback. <c>InstallationId</c> names the installation to roll back; it may be
/// left out only while the caller has one installation of the blueprint. <c>InputBindings</c> are values merged over the
/// stored ones of that installation, for inputs the chosen version needs.</summary>
public sealed record BlueprintRollbackRequest(
    [StringLength(256)] [NoControlCharacters] string Version,
    Guid? InstallationId = null,
    IReadOnlyDictionary<string, object?>? InputBindings = null);

/// <summary>Response from rollback endpoint. The publish outcome reads as the install response's does.</summary>
public sealed record BlueprintRollbackResponse(
    Guid WorkflowId,
    string WorkflowName,
    string FromVersion,
    string ToVersion,
    WorkflowSaveOutcome Outcome,
    Guid? VersionId,
    int? VersionNumber,
    IReadOnlyList<CompilationDiagnosticResponse> Diagnostics) : IWorkflowSaveAnswer
{
    public bool VersionPublished => Outcome == WorkflowSaveOutcome.Published;
    public bool PublishDeferred => Outcome == WorkflowSaveOutcome.PublishDeferred;

    /// <summary>Always empty: a rollback is an edit of the workflow, which refuses a secret it cannot keep instead of
    /// leaving it out.</summary>
    public IReadOnlyList<DroppedWorkflowSecretResponse> DroppedSecrets { get; init; } = [];
}

/// <summary>The result of uninstalling a blueprint. Retained workflows are left in place and become freely
/// deletable.</summary>
public sealed record BlueprintUninstallResponse(
    string BlueprintSlug,
    int InstallsRemoved,
    IReadOnlyCollection<Guid> DeletedWorkflowIds,
    IReadOnlyCollection<Guid> RetainedWorkflowIds);

/// <summary>One blueprint the caller has installed, one row per repository and blueprint id. The install id, the
/// version and the prior-version count come from the caller's marketplace install history; an installation with no
/// history (installed through install-with-inputs, or its repository was removed) has no install id and shows the
/// installation's own version. <c>RepositoryName</c> is null once the repository is removed, and
/// <c>LeftCatalogue</c> is true when its repository no longer lists the blueprint.</summary>
public sealed record InstalledBlueprintDto(
    Guid? InstallId,
    Guid RepositoryId,
    string? RepositoryName,
    string BlueprintSlug,
    string BlueprintName,
    string InstalledVersion,
    DateTimeOffset InstalledAtUtc,
    Guid InstalledByUserId,
    int PriorVersionCount,
    bool LeftCatalogue,
    IReadOnlyList<string> InstalledYankedVersions);
