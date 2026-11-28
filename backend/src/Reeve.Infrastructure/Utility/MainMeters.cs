namespace Reeve.Infrastructure.Utility;

internal static class MainMeters
{
    public sealed record Node(Guid Id, Guid? ParentMeterId, bool IncludeInCalculations, Guid SourceDeviceId, string SourceProperty);

    public sealed record Main(Guid DeviceId, string SourceProperty, IReadOnlyCollection<Guid> SubMeterDeviceIds);

    public static IReadOnlyList<Main> Of(IReadOnlyCollection<Node> electricityMeters)
    {
        var childrenByParent = electricityMeters
            .Where(m => m.ParentMeterId is not null)
            .ToLookup(m => m.ParentMeterId!.Value);
        return electricityMeters
            .Where(m => m.ParentMeterId is null && m.IncludeInCalculations && childrenByParent.Contains(m.Id))
            .GroupBy(m => m.SourceDeviceId)
            .Select(group => new Main(
                group.Key,
                group.First().SourceProperty,
                group.SelectMany(main => childrenByParent[main.Id])
                    .Select(child => child.SourceDeviceId)
                    .Where(deviceId => deviceId != group.Key)
                    .Distinct()
                    .ToList()))
            .ToList();
    }
}
