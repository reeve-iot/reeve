using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Auditing;
using Reeve.Application.Authentication;
using Reeve.Application.Authorization;
using Reeve.Contracts;
using Reeve.Domain.Authorization;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Authorization;

public sealed class PatScopeFilter(
    ReeveDbContext dbContext,
    IAuditWriter auditWriter) : IPatScopeFilter
{
    private readonly ReeveDbContext dbContext = dbContext;
    private readonly IAuditWriter auditWriter = auditWriter;

    public async Task<bool> AllowsDeviceAsync(ClaimsPrincipal principal, Guid deviceId, CancellationToken cancellationToken = default)
    {
        if (principal is null)
        {
            return false;
        }

        var scopeJson = principal.FindFirst(PatScopeClaims.ScopeJsonClaim)?.Value;
        if (string.IsNullOrWhiteSpace(scopeJson))
        {
            return true;
        }

        PatScope? scope;
        try
        {
            scope = PatScopeJson.TryParse(scopeJson);
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }

        if (scope is null)
        {
            return true;
        }

        var allowed = scope.Devices.Mode switch
        {
            PatDeviceFilterMode.All => true,
            PatDeviceFilterMode.Devices => scope.Devices.DeviceIds is not null && scope.Devices.DeviceIds.Contains(deviceId),
            PatDeviceFilterMode.Groups => await DeviceBelongsToAnyGroupAsync(scope.Devices.GroupIds ?? Array.Empty<Guid>(), deviceId, cancellationToken),
            _ => false,
        };

        if (!allowed)
        {
            var tokenIdString = principal.FindFirst(PatScopeClaims.TokenIdClaim)?.Value;
            if (Guid.TryParse(tokenIdString, out var tokenId))
                await EmitScopeMismatchAuditAsync(tokenId, deviceId, cancellationToken);
        }

        return allowed;
    }

    public async Task<IReadOnlySet<Guid>> FilterAllowedDevicesAsync(ClaimsPrincipal principal, IReadOnlyCollection<Guid> deviceIds, CancellationToken cancellationToken = default)
    {
        if (deviceIds.Count == 0)
        {
            return new HashSet<Guid>();
        }

        if (principal is null)
        {
            return new HashSet<Guid>(deviceIds);
        }

        var scopeJson = principal.FindFirst(PatScopeClaims.ScopeJsonClaim)?.Value;
        if (string.IsNullOrWhiteSpace(scopeJson))
        {
            return new HashSet<Guid>(deviceIds);
        }

        PatScope? scope;
        try
        {
            scope = PatScopeJson.TryParse(scopeJson);
        }
        catch (System.Text.Json.JsonException)
        {
            return new HashSet<Guid>();
        }

        if (scope is null)
        {
            return new HashSet<Guid>(deviceIds);
        }

        switch (scope.Devices.Mode)
        {
            case PatDeviceFilterMode.All:
                return new HashSet<Guid>(deviceIds);

            case PatDeviceFilterMode.Devices:
                var allowedIds = scope.Devices.DeviceIds is null
                    ? new HashSet<Guid>()
                    : new HashSet<Guid>(scope.Devices.DeviceIds);
                return new HashSet<Guid>(deviceIds.Where(allowedIds.Contains));

            case PatDeviceFilterMode.Groups:
                var groupIds = scope.Devices.GroupIds ?? Array.Empty<Guid>();
                if (groupIds.Count == 0)
                {
                    return new HashSet<Guid>();
                }

                var requested = new HashSet<Guid>(deviceIds);
                var matched = await dbContext.LogicalDevices
                    .AsNoTracking()
                    .Where(d => requested.Contains(d.Id) && d.RoomId.HasValue && groupIds.Contains(d.RoomId.Value))
                    .Select(d => d.Id)
                    .ToListAsync(cancellationToken);
                return new HashSet<Guid>(matched);

            default:
                return new HashSet<Guid>();
        }
    }

    private async Task<bool> DeviceBelongsToAnyGroupAsync(IReadOnlyList<Guid> groupIds, Guid deviceId, CancellationToken cancellationToken)
    {
        if (groupIds.Count == 0)
        {
            return false;
        }

        return await dbContext.LogicalDevices
            .AsNoTracking()
            .AnyAsync(d => d.Id == deviceId && d.RoomId.HasValue && groupIds.Contains(d.RoomId.Value), cancellationToken);
    }

    private async Task EmitScopeMismatchAuditAsync(Guid tokenId, Guid deviceId, CancellationToken cancellationToken)
    {
        try
        {
            await auditWriter.WriteAsync(
                new AuditEntry(
                    ActorUserId: null,
                    Action: "auth.pat.scope-mismatch",
                    EntityType: "auth",
                    EntityId: tokenId == Guid.Empty ? null : tokenId,
                    Metadata: new { tokenId, requestedDeviceId = deviceId, reason = "device_out_of_scope" }),
                cancellationToken);
        }
        catch
        {
        }
    }
}
