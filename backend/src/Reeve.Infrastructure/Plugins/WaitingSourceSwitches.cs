using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Devices;

namespace Reeve.Infrastructure.Plugins;

internal sealed partial class WaitingSourceSwitches(Guid instanceId, IServiceScopeFactory scopes, TimeProvider time, ILogger logger)
{
    private readonly ConcurrentDictionary<Guid, bool> waiting = new();

    internal void Add(Guid logicalDeviceId) => waiting[logicalDeviceId] = true;

    internal Task AnnounceAsync(Guid logicalDeviceId, CancellationToken cancellationToken) =>
        waiting.TryRemove(logicalDeviceId, out _) ? AnnounceAsync([logicalDeviceId]).WaitAsync(cancellationToken) : Task.CompletedTask;

    internal async Task AnnounceLeftAsync(TimeSpan bound)
    {
        Guid[] left = [.. waiting.Keys.Where(id => waiting.TryRemove(id, out _))];
        if (left.Length == 0)
        {
            return;
        }

        try
        {
            await AnnounceAsync(left).WaitAsync(bound, time);
        }
        catch (Exception exception)
        {
            LogNotAnnouncedAtStop(logger, exception, instanceId, left.Length);
        }
    }

    private async Task AnnounceAsync(IReadOnlyCollection<Guid> logicalDeviceIds)
    {
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IActiveSourceSwitches>().AnnounceAsync(logicalDeviceIds);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Plugin instance {InstanceId} stopped before the change of the active source of {DeviceCount} devices was announced. Helpers and waiting runs may see the new source only at its next report.")]
    private static partial void LogNotAnnouncedAtStop(ILogger logger, Exception exception, Guid instanceId, int deviceCount);
}
