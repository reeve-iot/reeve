using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Devices.MissingReferences;

public sealed class RemovedDeviceStopWorker(
    RemovedDeviceSignal signal,
    IServiceScopeFactory scopeFactory,
    ILogger<RemovedDeviceStopWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (await signal.Reader.WaitToReadAsync(stoppingToken).ConfigureAwait(false))
            {
                var names = new Dictionary<Guid, string>();
                while (signal.Reader.TryRead(out var batch))
                    foreach (var device in batch)
                        names[device.Id] = device.Name ?? string.Empty;
                await StopDependentsAsync(names, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    internal async Task StopDependentsAsync(IReadOnlyDictionary<Guid, string> removedNames, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var stopped = await scope.ServiceProvider.GetRequiredService<RemovedDeviceAutomations>()
                .StopAsync(null, removedNames, cancellationToken).ConfigureAwait(false);
            if (stopped.Disabled.Count > 0)
                logger.LogInformation("Stopped {Count} automation(s) that use removed device(s) {DeviceIds}.", stopped.Disabled.Count, string.Join(", ", removedNames.Keys));
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Stopping the automations that use removed device(s) {DeviceIds} failed; the device model retention pass retries within a minute.",
                string.Join(", ", removedNames.Keys));
        }
    }
}
