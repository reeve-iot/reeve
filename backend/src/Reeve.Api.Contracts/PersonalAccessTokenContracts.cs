using System.ComponentModel.DataAnnotations;
using Reeve.Contracts.Validation;

namespace Reeve.Contracts;

/// <summary>Request body for <c>POST /api/users/me/tokens</c>; a NULL optional field keeps the default of
/// full access, no IP restriction and no operator note.</summary>
public sealed record CreatePersonalAccessTokenRequest(
    [StringLength(200)][NoControlCharacters] string Name,
    DateTimeOffset? ExpiresAtUtc,
    PatScopePayload? Scopes = null,
    IReadOnlyList<string>? IpAllowlist = null,
    [StringLength(1000)][NoControlCharacters(AllowLineBreaks = true)] string? Notes = null);

/// <summary>The values of <see cref="PatDeviceFilterPayload.Mode"/>.</summary>
public static class PatDeviceFilterModes
{
    public const string All = "all";
    public const string Groups = "groups";
    public const string Devices = "devices";
}

public sealed record PatScopePayload(
    IReadOnlyList<string> Permissions,
    PatDeviceFilterPayload Devices);

public sealed record PatDeviceFilterPayload(
    string Mode,
    IReadOnlyList<Guid>? GroupIds = null,
    IReadOnlyList<Guid>? DeviceIds = null);

public sealed record CreatePersonalAccessTokenResponse(
    Guid Id,
    string Name,
    string Prefix,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? ExpiresAtUtc,
    string Token,
    PatScopePayload? Scopes = null,
    IReadOnlyList<string>? IpAllowlist = null,
    string? Notes = null,
    IReadOnlyList<string>? Warnings = null);

public sealed record PersonalAccessTokenResponse(
    Guid Id,
    string Name,
    string Prefix,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? LastUsedAtUtc,
    DateTimeOffset? ExpiresAtUtc,
    DateTimeOffset? RevokedAtUtc,
    PatScopePayload? Scopes = null,
    IReadOnlyList<string>? IpAllowlist = null,
    string? Notes = null);

/// <summary>Response for the admin bulk-revoke endpoint.</summary>
public sealed record AdminRevokeAllTokensResponse(int RevokedCount);
