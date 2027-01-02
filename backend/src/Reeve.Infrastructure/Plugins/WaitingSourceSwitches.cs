using System.Collections.Concurrent;
using System.Collections.Frozen;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Devices;

namespace Reeve.Infrastructure.Plugins;

internal sealed partial class WaitingSourceSwitches(Guid instanceId, IServiceScopeFactory scopes, TimeProvider time, ILogger logger)
{
    private readonly ConcurrentDictionary<Guid, bool> waiting = new();

    internal void Add(Guid logicalDeviceId, bool statePublished) =>
        waiting.AddOrUpdate(logicalDeviceId, statePublished, (_, before) => before && statePublished);

    internal Task AnnounceAsync(IReadOnlyCollection<Guid> logicalDeviceIds, CancellationToken cancellationToken)
    {
        var taken = Take(logicalDeviceIds);
        return taken.Ids.Count == 0 ? Task.CompletedTask : AnnounceAsync(taken).WaitAsync(cancellationToken);
    }

    internal async Task AnnounceLeftAsync(TimeSpan bound)
    {
        var left = Take(waiting.Keys);
        if (left.Ids.Count == 0)
        {
            return;
        }

        try
        {
            await AnnounceAsync(left with { Fed = FrozenSet<Guid>.Empty }).WaitAsync(bound, time);
        }
        catch (Exception exception)
        {
            LogNotAnnouncedAtStop(logger, exception, instanceId, left.Ids.Count);
        }
    }

    private Taken Take(IEnumerable<Guid> logicalDeviceIds)
    {
        var ids = new List<Guid>();
        var fed = new HashSet<Guid>();
        foreach (var id in logicalDeviceIds)
        {
            if (!waiting.TryRemove(id, out var statePublished))
            {
                continue;
            }

            ids.Add(id);
            if (statePublished)
            {
                fed.Add(id);
            }
        }

        return new Taken(ids, fed);
    }

    private async Task AnnounceAsync(Taken taken)
    {
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IActiveSourceSwitches>().AnnounceAsync(taken.Ids, taken.Fed);
    }

    private sealed record Taken(IReadOnlyCollection<Guid> Ids, IReadOnlySet<Guid> Fed);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Plugin instance {InstanceId} stopped before the change of the active source of {DeviceCount} devices was announced. Helpers and waiting runs may see the new source only at its next report.")]
    private static partial void LogNotAnnouncedAtStop(ILogger logger, Exception exception, Guid instanceId, int deviceCount);
}
