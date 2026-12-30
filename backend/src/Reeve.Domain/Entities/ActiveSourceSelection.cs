namespace Reeve.Domain.Entities;

public interface IFailoverCandidate
{
    Guid Id { get; }

    SourceHealth Health { get; }

    int Priority { get; }
}

public static class ActiveSourceSelection
{
    public static Guid? Select<TSource>(IReadOnlyList<TSource> sources, FailoverPolicy policy, Guid? lastActiveSourceId)
        where TSource : IFailoverCandidate
    {
        var bestIndex = -1;
        for (var i = 0; i < sources.Count; i++)
        {
            var source = sources[i];
            if (source.Health == SourceHealth.Offline)
            {
                continue;
            }

            if (policy == FailoverPolicy.Sticky && lastActiveSourceId == source.Id)
            {
                return source.Id;
            }

            if (bestIndex < 0 || source.Priority < sources[bestIndex].Priority)
            {
                bestIndex = i;
            }
        }

        return bestIndex < 0 ? null : sources[bestIndex].Id;
    }

    public static bool AnotherTookOver(Guid? before, Guid? after) => after is not null && after != before;

    public static DeviceAvailability AvailabilityOf(SourceHealth? activeSourceHealth) => activeSourceHealth switch
    {
        null => DeviceAvailability.Offline,
        SourceHealth.Online or SourceHealth.Degraded => DeviceAvailability.Online,
        SourceHealth.Offline => DeviceAvailability.Offline,
        _ => DeviceAvailability.Unknown,
    };
}
