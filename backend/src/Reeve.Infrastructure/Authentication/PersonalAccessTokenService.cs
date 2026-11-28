using System.Collections.Concurrent;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Authentication;
using Reeve.Application.Configuration;
using Reeve.Contracts;
using Reeve.Domain.Authorization;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Auditing;
using Reeve.Infrastructure.Persistence;
using AppAuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Authentication;

public sealed class PersonalAccessTokenService(
    ReeveDbContext dbContext,
    ISystemClock systemClock,
    ILogger<PersonalAccessTokenService> logger,
    IHubCredentialRevocationNotifier revocations,
    IDeploymentCapabilities capabilities) : IPersonalAccessTokenService
{
    private const int RawTokenByteLength = 32;
    private const int PrefixLength = 8;
    private static readonly TimeSpan LastUsedDebounce = TimeSpan.FromMinutes(5);
    private static readonly ConcurrentDictionary<Guid, DateTimeOffset> LastUsedFlushMarkers = new();

    private readonly ReeveDbContext dbContext = dbContext;
    private readonly ISystemClock systemClock = systemClock;
    private readonly ILogger<PersonalAccessTokenService> logger = logger;
    private readonly IDeploymentCapabilities capabilities = capabilities;

    public Task<PatIssueResult> IssueAsync(Guid userId, string name, DateTimeOffset? expiresAtUtc, CancellationToken cancellationToken = default, CapabilityCaller caller = CapabilityCaller.Actor)
    {
        return IssueAsync(new PatIssueRequest(userId, name, expiresAtUtc), cancellationToken, caller);
    }

    public async Task<PatIssueResult> IssueAsync(PatIssueRequest request, CancellationToken cancellationToken = default, CapabilityCaller caller = CapabilityCaller.Actor)
    {
        capabilities.Ensure(CapabilitySwitches.PersonalAccessTokens, caller, "Creating a personal access token is refused.");
        if (request.UserId == Guid.Empty)
        {
            throw new ArgumentException("User id is required.", nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.Name))
        {
            throw new ArgumentException("Token name is required.", nameof(request));
        }

        var now = systemClock.UtcNow;
        if (request.ExpiresAtUtc.HasValue && request.ExpiresAtUtc.Value <= now)
        {
            throw new ArgumentException("ExpiresAtUtc must be in the future.", nameof(request));
        }

        var rawTokenBody = GenerateRawTokenBody();
        var rawToken = PatAuthenticationDefaults.TokenPrefix + rawTokenBody;
        var hash = ComputeHash(rawToken);
        var prefix = BuildPrefix(rawTokenBody);

        var entity = PersonalAccessToken.Create(
            id: Guid.NewGuid(),
            userId: request.UserId,
            name: request.Name.Trim(),
            tokenHash: hash,
            prefix: prefix,
            createdAtUtc: now,
            expiresAtUtc: request.ExpiresAtUtc,
            scopesJson: request.ScopesJson,
            ipAllowlistJson: request.IpAllowlistJson,
            notes: request.Notes);

        dbContext.PersonalAccessTokens.Add(entity);
        AddAudit(new AppAuditEntry(
            ActorUserId: request.UserId,
            Action: "auth.pat.created",
            EntityType: "auth",
            EntityId: entity.Id,
            Metadata: new
            {
                tokenId = entity.Id,
                prefix = entity.Prefix,
                expiresAtUtc = entity.ExpiresAtUtc,
                hasScopes = request.ScopesJson is not null,
                hasIpAllowlist = request.IpAllowlistJson is not null,
                hasNotes = !string.IsNullOrWhiteSpace(request.Notes),
            }),
            now);
        await dbContext.SaveChangesAsync(cancellationToken);

        return new PatIssueResult(rawToken, ToResponse(entity));
    }

    public async Task<PatResolveResult> ResolveAsync(string rawToken, string schemeName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rawToken) || !TryParseRawToken(rawToken, out _))
        {
            return PatResolveResult.Failure(PatRejectionReason.InvalidFormat);
        }

        var hash = ComputeHash(rawToken);
        return Resolve(await WithOwnerPermissions().SingleOrDefaultAsync(t => t.TokenHash == hash, cancellationToken), schemeName);
    }

    public async Task<PatResolveResult> ResolveByIdAsync(Guid tokenId, string schemeName, CancellationToken cancellationToken = default) =>
        Resolve(await WithOwnerPermissions().SingleOrDefaultAsync(t => t.Id == tokenId, cancellationToken), schemeName);

    private IQueryable<PersonalAccessToken> WithOwnerPermissions() => dbContext.PersonalAccessTokens
        .AsNoTracking()
        .Include(t => t.User)
            .ThenInclude(u => u.UserRoles)
                .ThenInclude(ur => ur.Role)
                    .ThenInclude(r => r.RolePermissions)
                        .ThenInclude(rp => rp.Permission)
        .AsSingleQuery();

    private PatResolveResult Resolve(PersonalAccessToken? token, string schemeName)
    {
        if (token is null)
        {
            return PatResolveResult.Failure(PatRejectionReason.NotFound);
        }

        var now = systemClock.UtcNow;
        if (token.RevokedAtUtc is not null)
        {
            return PatResolveResult.Failure(PatRejectionReason.Revoked, token.Id);
        }

        if (token.ExpiresAtUtc.HasValue && token.ExpiresAtUtc.Value <= now)
        {
            return PatResolveResult.Failure(PatRejectionReason.Expired, token.Id);
        }

        var user = token.User;
        if (user is null || user.Status != UserStatus.Active)
        {
            return PatResolveResult.Failure(PatRejectionReason.Revoked, token.Id);
        }

        var principal = BuildPrincipal(user, schemeName, token);
        return PatResolveResult.Success(token.Id, principal);
    }

    public async Task<bool> RevokeAsync(Guid userId, Guid tokenId, PatAudit audit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(audit);

        var token = await dbContext.PersonalAccessTokens
            .SingleOrDefaultAsync(t => t.Id == tokenId && t.UserId == userId, cancellationToken);

        if (token is null)
        {
            return false;
        }

        var now = systemClock.UtcNow;
        var alreadyRevoked = token.RevokedAtUtc is not null;
        if (!alreadyRevoked)
        {
            token.Revoke(now);
        }

        AddAudit(new AppAuditEntry(
            ActorUserId: audit.ActorUserId,
            Action: audit.Action,
            EntityType: "auth",
            EntityId: tokenId,
            Metadata: new { tokenId, targetUserId = userId, scope = "single", alreadyRevoked }),
            now);
        await dbContext.SaveChangesAsync(cancellationToken);

        if (alreadyRevoked)
        {
            return true;
        }

        await revocations.RevokeCredentialAsync(HubCredentialKind.PersonalAccessToken, tokenId.ToString(), cancellationToken);
        LastUsedFlushMarkers.TryRemove(tokenId, out _);
        return true;
    }

    public async Task<IReadOnlyList<Guid>> RevokeAllForUserAsync(Guid userId, PatAudit audit, CancellationToken cancellationToken = default, CapabilityCaller caller = CapabilityCaller.Actor)
    {
        capabilities.Ensure(CapabilitySwitches.UserManagement, caller, "Revoking every token of a user is refused.");
        ArgumentNullException.ThrowIfNull(audit);
        if (userId == Guid.Empty)
        {
            return Array.Empty<Guid>();
        }

        var tokens = await dbContext.PersonalAccessTokens
            .Where(t => t.UserId == userId && t.RevokedAtUtc == null)
            .ToListAsync(cancellationToken);

        var now = systemClock.UtcNow;
        var revokedIds = new List<Guid>(tokens.Count);
        foreach (var token in tokens)
        {
            token.Revoke(now);
            revokedIds.Add(token.Id);
        }

        AddAudit(new AppAuditEntry(
            ActorUserId: audit.ActorUserId,
            Action: audit.Action,
            EntityType: "auth",
            EntityId: null,
            Metadata: new { targetUserId = userId, scope = "all", revokedTokenIds = revokedIds, revokedCount = revokedIds.Count }),
            now);
        await dbContext.SaveChangesAsync(cancellationToken);

        foreach (var id in revokedIds)
            await revocations.RevokeCredentialAsync(HubCredentialKind.PersonalAccessToken, id.ToString(), cancellationToken);

        foreach (var id in revokedIds)
        {
            LastUsedFlushMarkers.TryRemove(id, out _);
        }

        return revokedIds;
    }

    public async Task<IReadOnlyList<PersonalAccessTokenResponse>> ListForUserAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var entities = await dbContext.PersonalAccessTokens
            .AsNoTracking()
            .Where(t => t.UserId == userId)
            .OrderByDescending(t => t.CreatedAtUtc)
            .ToListAsync(cancellationToken);

        return entities.Select(ToResponse).ToList();
    }

    public async Task RecordUsageAsync(Guid tokenId, CancellationToken cancellationToken = default)
    {
        if (tokenId == Guid.Empty)
        {
            return;
        }

        var now = systemClock.UtcNow;
        if (LastUsedFlushMarkers.TryGetValue(tokenId, out var lastFlush) && now - lastFlush < LastUsedDebounce)
        {
            return;
        }

        var newMarker = now;
        var didMark = LastUsedFlushMarkers.AddOrUpdate(
            tokenId,
            _ => newMarker,
            (_, existing) => now - existing >= LastUsedDebounce ? newMarker : existing);

        if (didMark != newMarker)
        {
            return;
        }

        try
        {
            var token = await dbContext.PersonalAccessTokens
                .SingleOrDefaultAsync(t => t.Id == tokenId, cancellationToken);

            if (token is null)
            {
                return;
            }

            token.TouchLastUsed(now);
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            LastUsedFlushMarkers.TryRemove(tokenId, out _);
            logger.LogWarning(ex, "Failed to record PAT usage for token {TokenId}.", tokenId);
        }
    }

    private void AddAudit(AppAuditEntry entry, DateTimeOffset createdAtUtc) =>
        dbContext.AuditEntries.Add(AuditWriter.Entity(entry, createdAtUtc));

    internal static string ComputeHash(string rawToken)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(rawToken);
        var digest = SHA256.HashData(bytes);
        return Convert.ToHexString(digest).ToLowerInvariant();
    }

    internal static bool TryParseRawToken(string rawToken, out string body)
        => TryParseRawTokenBody(rawToken, PatAuthenticationDefaults.TokenPrefix, out body);

    internal static bool TryParseRawTokenBody(string? rawToken, string prefix, out string body)
    {
        body = string.Empty;
        if (string.IsNullOrWhiteSpace(rawToken))
        {
            return false;
        }

        if (!rawToken.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var candidate = rawToken[prefix.Length..];
        if (candidate.Length != 43)
        {
            return false;
        }

        foreach (var ch in candidate)
        {
            var ok = (ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch == '-' || ch == '_';
            if (!ok)
            {
                return false;
            }
        }

        body = candidate;
        return true;
    }

    private static string GenerateRawTokenBody()
    {
        Span<byte> buffer = stackalloc byte[RawTokenByteLength];
        RandomNumberGenerator.Fill(buffer);
        return WebEncoders.Base64UrlEncode(buffer);
    }

    private static string BuildPrefix(string rawTokenBody)
    {
        var first = rawTokenBody.Length >= 4 ? rawTokenBody[..4] : rawTokenBody.PadRight(4, '0');
        return PatAuthenticationDefaults.TokenPrefix + first;
    }

    private static ClaimsPrincipal BuildPrincipal(User user, string schemeName, PersonalAccessToken? token = null)
    {
        var roles = user.UserRoles.Select(ur => ur.Role).ToArray();
        var userPermissions = AuthorizationPolicyEvaluator.ResolvePermissions(roles);

        IReadOnlyCollection<string> effectivePermissions = userPermissions;
        PatScope? scope = null;
        if (token is not null && !string.IsNullOrWhiteSpace(token.ScopesJson))
        {
            scope = PatScopeJson.TryParse(token.ScopesJson);
            if (scope is not null)
            {
                effectivePermissions = scope.Permissions.Intersect(userPermissions);
            }
        }

        if (token is not null)
        {
            effectivePermissions = PatCapabilityCeiling.Clamp(effectivePermissions);
        }

        var orderedRoles = roles
            .Select(r => r.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new(ClaimTypes.Name, user.UserName),
            new(AuthenticationConstants.TokenTypeClaim, AuthenticationConstants.AccessTokenType),
        };

        foreach (var role in orderedRoles)
        {
            claims.Add(new Claim(AuthenticationConstants.RolesClaim, role));
        }

        foreach (var permission in effectivePermissions)
        {
            claims.Add(new Claim(AuthenticationConstants.PermissionsClaim, permission));
        }

        if (token is not null)
        {
            claims.Add(new Claim(PatScopeClaims.TokenIdClaim, token.Id.ToString()));

            if (scope is not null)
            {
                claims.Add(new Claim(PatScopeClaims.ScopeJsonClaim, PatScopeJson.Serialize(scope)));
            }

            if (!string.IsNullOrWhiteSpace(token.IpAllowlistJson))
            {
                claims.Add(new Claim(PatScopeClaims.IpAllowlistJsonClaim, token.IpAllowlistJson));
            }
        }

        var identity = new ClaimsIdentity(claims, schemeName);
        return new ClaimsPrincipal(identity);
    }

    private static PersonalAccessTokenResponse ToResponse(PersonalAccessToken entity)
    {
        PatScopePayload? scopePayload = null;
        if (!string.IsNullOrWhiteSpace(entity.ScopesJson))
        {
            try
            {
                var scope = PatScopeJson.TryParse(entity.ScopesJson);
                if (scope is not null)
                {
                    var perms = scope.Permissions.IsWildcard
                        ? new[] { "*" }
                        : scope.Permissions.Codes.ToArray();
                    var modeStr = scope.Devices.Mode switch
                    {
                        PatDeviceFilterMode.All => "all",
                        PatDeviceFilterMode.Groups => "groups",
                        PatDeviceFilterMode.Devices => "devices",
                        _ => "all",
                    };
                    scopePayload = new PatScopePayload(perms, new PatDeviceFilterPayload(
                        modeStr,
                        scope.Devices.GroupIds,
                        scope.Devices.DeviceIds));
                }
            }
            catch (System.Text.Json.JsonException)
            {
                scopePayload = null;
            }
        }

        IReadOnlyList<string>? ipAllowlist = null;
        if (!string.IsNullOrWhiteSpace(entity.IpAllowlistJson))
        {
            try
            {
                ipAllowlist = System.Text.Json.JsonSerializer.Deserialize<List<string>>(entity.IpAllowlistJson);
            }
            catch (System.Text.Json.JsonException)
            {
                ipAllowlist = null;
            }
        }

        return new PersonalAccessTokenResponse(
            entity.Id,
            entity.Name,
            entity.Prefix,
            entity.CreatedAtUtc,
            entity.LastUsedAtUtc,
            entity.ExpiresAtUtc,
            entity.RevokedAtUtc,
            scopePayload,
            ipAllowlist,
            entity.Notes);
    }
}
