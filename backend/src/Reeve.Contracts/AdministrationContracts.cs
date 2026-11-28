using System.ComponentModel.DataAnnotations;
using Reeve.Contracts.Validation;

namespace Reeve.Contracts;

public sealed record ExternalIdentityLinkResponse(
    Guid Id,
    string Issuer,
    string Subject,
    string? ProviderName,
    DateTimeOffset LinkedAtUtc);

/// <summary>A sign-in link that works (provider still configured and enabled). Deliberately carries neither
/// issuer, subject, nor provider id — <see cref="LinkId"/> is enough for a caller matching it against its own rows.</summary>
public sealed record UsableSignInLinkResponse(Guid LinkId, string ProviderName);

/// <summary>What an account can actually sign in with, as opposed to what rows it happens to own.
/// A separate endpoint because a client can't tell a live link from a dead one from <see cref="AdminUserResponse"/>'s raw rows alone.</summary>
public sealed record AdminSignInMethodsResponse(bool HasPassword, IReadOnlyCollection<UsableSignInLinkResponse> UsableLinks);

/// <summary>Attaches an identity-provider subject to a household account. Issuer and display name come from
/// the configured provider, not the request — the administrator supplies only the opaque <c>sub</c> claim.</summary>
public sealed record LinkExternalIdentityRequest(
    [Required] Guid ProviderId,
    [Required] [StringLength(200)] [NoControlCharacters] string Subject);

public sealed record AdminUserResponse(
    Guid Id,
    string UserName,
    string DisplayName,
    string? Email,
    string Status,
    bool IsBuiltInAdministrator,
    bool HasLocalCredential,
    IReadOnlyCollection<Guid> RoleIds,
    IReadOnlyCollection<string> RoleNames,
    IReadOnlyCollection<ExternalIdentityLinkResponse> ExternalIdentityLinks);

public sealed record CreateAdminUserRequest(
    [Required] [StringLength(100)] string UserName,
    [Required] [StringLength(200)] string DisplayName,
    [StringLength(320)] string? Email,
    [Required] [StringLength(50)] string Status,
    [StringLength(200)] string? Password,
    IReadOnlyCollection<Guid>? RoleIds);

public sealed record UpdateAdminUserRequest(
    [Required] [StringLength(200)] string DisplayName,
    [StringLength(320)] string? Email,
    [Required] [StringLength(50)] string Status,
    [StringLength(200)] string? Password);

public sealed record AdminRoleResponse(
    Guid Id,
    string Name,
    string Description,
    bool IsSystem,
    IReadOnlyCollection<string> PermissionCodes);

public sealed record CreateAdminRoleRequest(
    [Required] [StringLength(100)] string Name,
    [Required] [StringLength(500)] string Description,
    IReadOnlyCollection<string> PermissionCodes);

public sealed record UpdateAdminRoleRequest(
    [Required] [StringLength(100)] string Name,
    [Required] [StringLength(500)] string Description,
    IReadOnlyCollection<string> PermissionCodes);

public sealed record PermissionResponse(Guid Id, string Code, string DisplayName, string Description, bool IsSystem);

public sealed record UpdateUserRolesRequest(IReadOnlyCollection<Guid> RoleIds);

public sealed record DeviceAccessTimeWindowResponse(
    Guid Id,
    string DayOfWeek,
    string StartTime,
    string EndTime);

public sealed record DeviceAccessTimeWindowRequest(
    [StringLength(256)] [NoControlCharacters] string DayOfWeek,
    [StringLength(256)] [NoControlCharacters] string StartTime,
    [StringLength(256)] [NoControlCharacters] string EndTime);

public sealed record SetDeviceAccessTimeWindowsRequest(IReadOnlyCollection<DeviceAccessTimeWindowRequest> TimeWindows);

public sealed record UserDeviceAccessResponse(
    Guid DeviceId,
    string DeviceName,
    string? RoomName,
    string? OverrideMode,
    bool CanView,
    bool CanControl,
    string ResolutionSource,
    IReadOnlyCollection<DeviceAccessTimeWindowResponse>? TimeWindows = null);

public sealed record UpdateUserDeviceAccessRequest([StringLength(256)] [NoControlCharacters] string? Mode);

public sealed record SceneAccessTimeWindowResponse(
    Guid Id,
    string DayOfWeek,
    string StartTime,
    string EndTime);

public sealed record SceneAccessTimeWindowRequest(
    [StringLength(256)] [NoControlCharacters] string DayOfWeek,
    [StringLength(256)] [NoControlCharacters] string StartTime,
    [StringLength(256)] [NoControlCharacters] string EndTime);

public sealed record SetSceneAccessTimeWindowsRequest(IReadOnlyCollection<SceneAccessTimeWindowRequest> TimeWindows);

public sealed record UserSceneAccessResponse(
    Guid SceneId,
    string SceneName,
    bool IsEnabled,
    string? OverrideMode,
    bool CanAccess,
    string ResolutionSource,
    IReadOnlyCollection<SceneAccessTimeWindowResponse>? TimeWindows = null);

/// <summary>Changes a user's access to a scene. <c>Mode</c> = <c>"Hidden"</c> revokes access; <c>null</c>
/// (or absent) re-grants it by removing any override.</summary>
public sealed record UpdateUserSceneAccessRequest([StringLength(256)] [NoControlCharacters] string? Mode);

public sealed record AuditLogFilter(
    DateTimeOffset? FromUtc = null,
    DateTimeOffset? ToUtc = null,
    string? EventType = null,
    string? Scope = null,
    Guid? ActorUserId = null,
    string? ActionPrefix = null);

/// <summary>The time window the audit filter lists (distinct event types, scopes and actors) are drawn from.</summary>
public sealed record AuditFacetsFilter(
    DateTimeOffset? FromUtc = null,
    DateTimeOffset? ToUtc = null);

/// <summary>An actor that appears in the audit log. <c>DisplayName</c> is null once the user is deleted.</summary>
public sealed record AuditActorFacet(Guid Id, string? DisplayName);

/// <summary>The values the audit log filters offer: what the log actually contains in the window.</summary>
public sealed record AuditFacetsResponse(
    IReadOnlyCollection<string> EventTypes,
    IReadOnlyCollection<string> Scopes,
    IReadOnlyCollection<AuditActorFacet> Actors);

public sealed record PaginationOptions(
    int Page = 1,
    int PageSize = 50);

public sealed record AuditEntryResponse(
    Guid Id,
    Guid? UserId,
    string EventType,
    string Scope,
    string Description,
    string? MetadataJson,
    DateTimeOffset CreatedAtUtc,
    string? UserDisplayName = null);

public sealed record PaginatedAuditEntriesResponse(
    IReadOnlyCollection<AuditEntryResponse> Entries,
    int Page,
    int PageSize,
    int TotalCount);
