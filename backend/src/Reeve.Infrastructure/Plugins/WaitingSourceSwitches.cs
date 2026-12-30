using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Devices;

namespace Reeve.Infrastructure.Plugins;

internal sealed partial class WaitingSourceSwitches(Guid instanceId, IServiceScopeFactory scopes, TimeProvider time, ILogger logger)
{
    private readonly ConcurrentDictionary<Guid, bool> waiting = new();

    internal void Add(Guid logicalDeviceId, bool statePublished) =>
        waiting.AddOrUpdate(logicalDeviceId, statePublished, (_, before) => before && statePublished);

    internal Task AnnounceAsync(Guid logicalDeviceId, CancellationToken cancellationToken) =>
        waiting.TryRemove(logicalDeviceId, out var statePublished)
            ? AnnounceAsync(switches => statePublished
                ? switches.AnnounceWithoutStateAsync(logicalDeviceId)
                : switches.AnnounceAsync([logicalDeviceId])).WaitAsync(cancellationToken)
            : Task.CompletedTask;

    internal async Task AnnounceLeftAsync(TimeSpan bound)
    {
        Guid[] left = [.. waiting.Keys.Where(id => waiting.TryRemove(id, out _))];
        if (left.Length == 0)
        {
            return;
        }

        try
        {
            await AnnounceAsync(switches => switches.AnnounceAsync(left)).WaitAsync(bound, time);
        }
        catch (Exception exception)
        {
            LogNotAnnouncedAtStop(logger, exception, instanceId, left.Length);
        }
    }

    private async Task AnnounceAsync(Func<IActiveSourceSwitches, Task> announce)
    {
        await using var scope = scopes.CreateAsyncScope();
        await announce(scope.ServiceProvider.GetRequiredService<IActiveSourceSwitches>());
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Plugin instance {InstanceId} stopped before the change of the active source of {DeviceCount} devices was announced. Helpers and waiting runs may see the new source only at its next report.")]
    private static partial void LogNotAnnouncedAtStop(ILogger logger, Exception exception, Guid instanceId, int deviceCount);
}
