using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Devices.MissingReferences;
using Reeve.Infrastructure.Devices.Reconciling;

namespace Reeve.Infrastructure.Devices.ModelChanges;

internal static partial class RemovedDeviceReaction
{
    public static Func<DeviceState, CancellationToken, Task> Create(IServiceProvider services)
    {
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var followUps = services.GetRequiredService<DeviceFollowUpsRequest>();
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(RemovedDeviceReaction));
        DeviceState? before = null;
        return async (state, _) =>
        {
            var removed = before?.DeviceIds.Where(id => state.NameOf(id) is null).ToDictionary(id => id, id => before.NameOf(id)!);
            if (removed is { Count: > 0 })
            {
                await using var scope = scopes.CreateAsyncScope();
                var stopped = await scope.ServiceProvider.GetRequiredService<RemovedDeviceAutomations>()
                    .StopAsync(removed, CancellationToken.None).ConfigureAwait(false);
                if (stopped.Count > 0 && logger.IsEnabled(LogLevel.Information))
                {
                    var deviceIds = string.Join(", ", removed.Keys);
                    LogStopped(logger, stopped.Count, deviceIds);
                }
            }

            before = state;
            await followUps.AskAsync().ConfigureAwait(false);
        };
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Stopped {Count} automation(s) that use removed device(s) {DeviceIds}.")]
    private static partial void LogStopped(ILogger logger, int count, string deviceIds);
}
