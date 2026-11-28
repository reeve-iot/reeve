namespace Reeve.Application.Devices;

public sealed class DeviceViewers
{
    private DeviceViewers(Guid[] userIds)
    {
        UserIds = userIds;
        GroupNames = Array.ConvertAll(userIds, GroupName);
    }

    public IReadOnlyCollection<Guid> UserIds { get; }

    public IReadOnlyList<string> GroupNames { get; }

    public static string GroupName(Guid userId) => $"user_{userId}";

    public static DeviceViewers From(IEnumerable<Guid> userIds) => new(userIds.Distinct().ToArray());
}
