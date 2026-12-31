using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;

namespace Reeve.Infrastructure.Utility;

internal class UtilityDeviceAccessFilter(DeviceAccessContextProvider accessContexts)
{
    public virtual async Task<HashSet<Guid>> FilterAccessibleDeviceIdsAsync(
        Guid userId,
        IEnumerable<Guid> deviceIds,
        CancellationToken ct)
    {
        var ids = deviceIds.Distinct().ToList();
        if (ids.Count == 0) return new HashSet<Guid>();

        var ctx = await accessContexts.GetAsync(userId, ct);
        var allowed = new HashSet<Guid>();
        foreach (var id in ids)
        {
            if (ResolveCanView(ctx, id)) allowed.Add(id);
        }
        return allowed;
    }

    public Task<IReadOnlySet<Guid>> FilterWithinTokenScopeAsync(IReadOnlyCollection<Guid> deviceIds, CancellationToken ct) =>
        accessContexts.FilterWithinPatScopeAsync(deviceIds, ct);

    private static bool ResolveCanView(UserAccessContext context, Guid deviceId)
    {
        if (context.Overrides.TryGetValue(deviceId, out var mode))
            return mode != DeviceAccessOverrideMode.Hidden;
        return context.BaseCanView;
    }
}
