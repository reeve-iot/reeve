using Reeve.Domain.Permissions;

namespace Reeve.Api.Hubs;

public static class HelperHubGroups
{
    public const string Readers = "helper_readers";

    public static string Managers { get; } = $"perm:{PermissionCodes.HelpersManage}";

    public static string Reader(Guid userId) => $"helper_reader:{userId}";

    public static IEnumerable<string> For(Guid userId, IReadOnlyCollection<string> codes, DeviceConnectionScope scope)
    {
        if (codes.Contains(PermissionCodes.HelpersManage))
        {
            yield return Managers;
        }

        if (!PermissionCodes.HelperReaders.Any(codes.Contains))
        {
            yield break;
        }

        yield return Readers;
        if (scope.StandsInForOwner)
        {
            yield return Reader(userId);
        }
    }
}
