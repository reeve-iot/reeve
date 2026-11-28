using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Core.Android;

public sealed record PresenceHouseholdMember(Guid UserId, string Name, Func<Task<UserLocationResponse>> FetchLatest);

public static class PresenceHouseholdSource
{
    private const string UnnamedMember = "Household member";

    public static async Task<IReadOnlyList<PresenceHouseholdMember>?> LoadAsync(
        IReeveApiClient apiClient,
        IEnumerable<string>? permissions,
        Action<string> log,
        CancellationToken cancellationToken)
    {
        if (!MobilePermissions.CanSeeHouseholdLocations(permissions))
        {
            return null;
        }

        if (permissions!.Contains(MobilePermissions.UsersManage))
        {
            try
            {
                var roster = await apiClient.GetUsersAsync(cancellationToken).ConfigureAwait(false);
                return roster
                    .Select(member => new PresenceHouseholdMember(
                        member.Id,
                        member.DisplayName,
                        () => apiClient.GetUserLatestLocationAsync(member.Id, null, null, cancellationToken)))
                    .ToList();
            }
            catch (Exception ex)
            {
                log($"household roster unavailable — {ex.GetType().Name}: {ex.Message}");
            }
        }

        try
        {
            var fixes = await apiClient.GetLatestUserLocationsAsync(cancellationToken).ConfigureAwait(false);
            return fixes
                .GroupBy(fix => fix.UserId)
                .Select(group =>
                {
                    var latest = group.MaxBy(fix => fix.RecordedAtUtc)!;
                    return new PresenceHouseholdMember(group.Key, NameFromDeviceLabel(group), () => Task.FromResult(latest));
                })
                .ToList();
        }
        catch (Exception ex)
        {
            log($"household locations unavailable — {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    public static string NameFromDeviceLabel(IEnumerable<UserLocationResponse> fixes)
    {
        var label = fixes.Select(fix => fix.DeviceLabel).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        if (label is null)
        {
            return UnnamedMember;
        }

        var separator = label.IndexOf(" — ", StringComparison.Ordinal);
        return separator > 0 ? label[..separator] : label;
    }
}
