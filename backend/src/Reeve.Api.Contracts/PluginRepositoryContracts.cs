using System.ComponentModel.DataAnnotations;
using Reeve.Contracts.Validation;
using Reeve.Contracts.Workloads;
using Reeve.Workloads.Abstractions.Contracts;

namespace Reeve.Contracts;

/// <summary>A GitHub-backed plugin distribution source, with optional signing key fields
/// (<c>PublicKeyMlDsa65</c> base64 of the 1952 bytes of an ML-DSA-65 public key, null = no signing configured).</summary>
public sealed record PluginRepositoryDto(
    Guid Id,
    string Slug,
    string DisplayName,
    string? Description,
    bool IsEnabled,
    string Provider,
    DateTimeOffset? LastSyncedAtUtc,
    string? LastSyncError,
    Guid CreatedByUserId,
    DateTimeOffset CreatedAtUtc,
    string? PublicKeyMlDsa65 = null,
    string? SignedByIdentifier = null,
    Guid? CredentialId = null,
    Guid? OwnerIndexId = null,
    string? ProposedPublicKeyMlDsa65 = null,
    string? ProposedSignedByIdentifier = null,
    Guid? ProposedByIndexId = null,
    DateTimeOffset? ProposedAtUtc = null,
    string SigningKeyState = "NotConfigured",
    string? PublicKeyFingerprint = null,
    string? ProposedPublicKeyFingerprint = null,
    bool ProposedPublicKeyIsTrusted = false,
    int ActiveTrustedKeyCount = 0);

/// <summary>Updates the ML-DSA-65 signing key on a plugin repository. <c>PublicKeyMlDsa65</c> is the base64 of
/// the 1952 bytes of the key; either field set to null clears it.</summary>
public sealed record SetPluginRepositorySigningKeyRequest(
    [StringLength(2604)] string? PublicKeyMlDsa65,
    [StringLength(200)] [NoControlCharacters] string? SignedByIdentifier);

/// <summary>A publisher signing key the operator has trusted. Scope is global — an active entry verifies
/// releases in any repository, though a repository's own key still takes precedence for that repository.
/// Source is "config" (declared by the deployment, read-only, with no user or time of its own), "builtin" (the
/// official publisher key the host ships trusted, with no user of its own; revocable like any stored key) or "db".</summary>
public sealed record TrustedSigningKeyDto(
    Guid Id,
    string PublicKeyMlDsa65,
    string? PublicKeyFingerprint,
    string? SignedByIdentifier,
    Guid? TrustedByUserId,
    DateTimeOffset? TrustedAtUtc,
    string? Note,
    bool IsActive,
    DateTimeOffset? RevokedAtUtc = null,
    Guid? RevokedByUserId = null,
    string Source = "db");

/// <summary>Adds a key to the trusted list, or reinstates it if the operator had revoked it.</summary>
public sealed record TrustSigningKeyRequest(
    [Required] [StringLength(2604)] string PublicKeyMlDsa65,
    [StringLength(200)] [NoControlCharacters] string? SignedByIdentifier = null,
    [StringLength(500)] [NoControlCharacters] string? Note = null);

/// <param name="Slug">GitHub <c>owner/repo</c>, or for OCI the registry base reference without a tag.</param>
/// <param name="Provider">"GitHub" (default) or "Oci".</param>
public sealed record AddPluginRepositoryRequest(
    [Required] [StringLength(200)] [NoControlCharacters] string Slug,
    [Required] [StringLength(200)] [NoControlCharacters] string DisplayName,
    [StringLength(1000)] [NoControlCharacters] string? Description = null,
    [StringLength(40)] string Provider = "GitHub",
    Guid? CredentialId = null);

/// <summary>A single release row cached for a plugin repository; <see cref="ManifestJson"/> is the raw
/// <c>reeve-plugin.json</c> document fetched from GitHub. <c>PlatformRefusal</c> says why an executable does not run on
/// the platform of this host, null when it does and for every .NET plugin. <c>Python</c> says which Python a plugin written
/// in Python needs and is null for every other plugin.</summary>
public sealed record PluginRepositoryReleaseDto(
    Guid Id,
    Guid RepositoryId,
    string Version,
    DateTimeOffset ReleasedAtUtc,
    string ManifestJson,
    string AssetDownloadUrl,
    string Sha256,
    bool IsYanked,
    DateTimeOffset CreatedAtUtc,
    string? PlatformRefusal = null,
    PluginReleasePythonDto? Python = null);

/// <summary>The Python a version of a plugin needs. <c>Needed</c> is the text to show, such as "Python 3.14, 3.15" or
/// "Python 3.13 or later". <c>UnfitPools</c> lists each pool whose saved setting offers no such Python. <c>Refusal</c> says
/// why the version cannot be installed now and what to do about it: the pool the plugin already runs in does not fit, or,
/// for a plugin no pool holds yet, no pool does. It is null when the version can be installed.</summary>
public sealed record PluginReleasePythonDto(
    string Needed,
    IReadOnlyList<PluginPoolPythonRefusalDto> UnfitPools,
    string? Refusal = null);

/// <summary>A pool that has no Python a version of a plugin runs on, and what to choose instead.</summary>
public sealed record PluginPoolPythonRefusalDto(string PoolId, string Reason);

public sealed record InstallPluginFromRepositoryRequest(
    [StringLength(256)] [NoControlCharacters] string Version,
    [StringLength(200)] [NoControlCharacters] string DisplayName,
    bool IsEnabled = false,
    IReadOnlyDictionary<string, string>? Config = null,
    IReadOnlyList<string>? AcknowledgedAnomalies = null,
    IReadOnlyList<string>? GrantedPermissions = null,
    IReadOnlyList<string>? GrantedDeviceTypes = null,
    IReadOnlyList<string>? GrantedHosts = null,
    bool WorkloadConsentAcknowledged = false,
    IReadOnlyDictionary<string, string?>? DeploymentParameters = null,
    IReadOnlyList<string>? AdoptDeclaredResourceWorkloadIds = null,
    Guid? InstanceId = null,
    [StringLength(63)] string? PoolId = null);

public sealed record InstallPluginFromRepositoryResponse(
    string PluginTypeId,
    string Version,
    Guid? WorkloadUpdateIntentId = null,
    string? HostUpgradeReason = null,
    string? ArtifactRejectedReason = null);

/// <summary>One anomaly surfaced to the operator in a confirmation challenge.</summary>
public sealed record PluginUpdateAnomalyDto(string Code, string Severity, string? Previous, string? Candidate);
