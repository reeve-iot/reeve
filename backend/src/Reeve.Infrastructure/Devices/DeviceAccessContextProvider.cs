using Microsoft.Extensions.Logging;
using Reeve.Application.Configuration;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Generations;
using Reeve.Contracts;
using Reeve.Domain.Authorization;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Authorization;
using Reeve.Infrastructure.Authorization.Reconciling;

namespace Reeve.Infrastructure.Devices;

public sealed record UserAccessContext(
    bool BaseCanView,
    bool BaseCanControl,
    IReadOnlyDictionary<Guid, DeviceAccessOverrideMode> Overrides,
    IReadOnlyDictionary<Guid, IReadOnlyList<(DayOfWeek DayOfWeek, TimeOnly StartTime, TimeOnly EndTime)>> TimeWindows,
    string? HomeTimeZoneId)
{
    public SenderNames Senders { get; init; } = SenderNames.Nobody;
}

public sealed class DeviceAccessContextProvider(
    IConfigView<AccessState> access,
    IAuthorizationService authorizationService,
    ICurrentUserAccessor currentUserAccessor,
    IFeatureConfig<HomeConfig> homeConfig,
    ILogger<DeviceAccessContextProvider> logger)
{
    public async Task<UserAccessContext> GetAsync(Guid userId, CancellationToken cancellationToken)
    {
        var state = access.Current;
        var principal = currentUserAccessor.Principal;
        var tokenId = principal?.FindFirst(PatScopeClaims.TokenIdClaim)?.Value;
        var principalUserId = Guid.TryParse(principal?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value, out var parsedUserId)
            ? parsedUserId
            : (Guid?)null;
        if (!string.IsNullOrEmpty(tokenId) && principalUserId is null)
        {
            throw new InvalidOperationException("A personal-access-token principal carries no user identity; the effective permission set cannot be resolved.");
        }

        var codes = !string.IsNullOrEmpty(tokenId) && principalUserId == userId
            ? await authorizationService.GetPermissionCodesAsync(userId, cancellationToken)
            : state.RoleCodesOf(userId);

        return WithHomeTimeZone(state.ContextOf(userId, codes));
    }

    private UserAccessContext WithHomeTimeZone(UserAccessContext context)
    {
        var zone = (homeConfig.TryGet() ?? throw new ConfigurationNotLoadedException(nameof(ConfigGroup.Home))).TimeZoneId;
        if (context.TimeWindows.Count > 0 && AccessTimeWindows.FindHomeTimeZone(zone) is null)
        {
            HouseholdTimeZone.ReportUnresolvable(zone, logger);
        }

        return context with { HomeTimeZoneId = zone };
    }

    public static EffectiveDeviceAccessResponse ResolveAccess(UserAccessContext context, Guid deviceId, DateTimeOffset utcNow)
    {
        DeviceAccessOverrideMode? overrideMode = context.Overrides.TryGetValue(deviceId, out var resolvedOverrideMode) ? resolvedOverrideMode : null;
        var windows = context.TimeWindows.TryGetValue(deviceId, out var deviceWindows) ? deviceWindows : [];
        var isTimeRestricted = windows.Count > 0;
        var isWithinWindow = AuthorizationPolicyEvaluator.IsWithinAllowedWindow(windows, utcNow, context.HomeTimeZoneId);

        var permissionCodes = new List<string>();
        if (context.BaseCanView)
        {
            permissionCodes.Add(PermissionCodes.DevicesView);
        }

        if (context.BaseCanControl)
        {
            permissionCodes.Add(PermissionCodes.DevicesControl);
        }

        var resolved = AuthorizationPolicyEvaluator.ResolveDeviceAccess(permissionCodes, overrideMode, isWithinWindow, isTimeRestricted);
        return new EffectiveDeviceAccessResponse(deviceId, resolved.CanView, resolved.CanControl, resolved.ResolutionSource.ToString(), resolved.OverrideMode?.ToString(), resolved.IsTimeRestricted, resolved.IsWithinAllowedWindow);
    }

    public async Task<IReadOnlySet<Guid>> FilterWithinPatScopeAsync(IReadOnlyCollection<Guid> deviceIds, CancellationToken cancellationToken)
    {
        var principal = currentUserAccessor.Principal;
        return principal is null || deviceIds.Count == 0
            ? deviceIds.ToHashSet()
            : await authorizationService.FilterDevicesWithinPatScopeAsync(principal, deviceIds, cancellationToken);
    }

    public async Task EnsureDeviceWithinPatScopeAsync(Guid deviceId, CancellationToken cancellationToken)
    {
        var principal = currentUserAccessor.Principal;
        if (principal is null)
        {
            return;
        }

        var withinScope = await authorizationService.IsDeviceWithinPatScopeAsync(principal, deviceId, cancellationToken);
        if (!withinScope)
        {
            throw new DeviceAccessDeniedException(deviceId);
        }
    }
}
