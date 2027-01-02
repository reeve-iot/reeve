using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Devices.ModelChanges;

public sealed partial class DeviceModelJobRunner(IServiceScopeFactory scopes, ILogger<DeviceModelJobRunner> logger)
{
    private const string HandlerFailed = "handler-failed";

    public async Task<TimeSpan?> DrainAsync(IReadOnlyCollection<string> kinds, CancellationToken stop)
    {
        while (await RunNextAsync(kinds, stop).ConfigureAwait(false))
        {
        }

        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IDeviceModelJobStore>().NextAttemptInAsync(kinds, stop).ConfigureAwait(false);
    }

    private async Task<bool> RunNextAsync(IReadOnlyCollection<string> kinds, CancellationToken stop)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var store = services.GetRequiredService<IDeviceModelJobStore>();
        await store.FailExpiredRedescribeAsync(stop).ConfigureAwait(false);
        if (await store.TryClaimAsync(kinds, stop).ConfigureAwait(false) is not { } job)
        {
            return false;
        }

        Guid? modelEventId;
        try
        {
            modelEventId = await HandleAsync(services, job, stop).ConfigureAwait(false);
        }
        catch (Exception exception) when (!stop.IsCancellationRequested)
        {
            await StoreFailureAsync(services, store, job, exception, stop).ConfigureAwait(false);
            return true;
        }

        await StoreEndAsync(services, store, job, modelEventId, stop).ConfigureAwait(false);
        return true;
    }

    private static async Task<Guid?> HandleAsync(IServiceProvider services, DeviceModelJob job, CancellationToken stop)
    {
        switch (job.Kind)
        {
            case DeviceModelJobKinds.Redescribe:
                await services.GetRequiredService<IDeviceModelRedescribeHandler>().HandleAsync(job, stop).ConfigureAwait(false);
                return null;
            case DeviceModelJobKinds.Collapse:
                return await services.GetRequiredService<IDeviceModelCollapseHandler>().HandleAsync(job, stop).ConfigureAwait(false);
            default:
                var settle = job.Kind == DeviceModelJobKinds.Settle;
                await services.GetRequiredService<IDeviceModelRevalidator>().RevalidateDeviceAsync(
                    job.DeviceId,
                    job.ModelEventId is null && !settle ? RevalidationMode.Passthrough : RevalidationMode.Structural,
                    job.ModelEventId,
                    settle ? null : job.ChangedKeys?.ToHashSet(),
                    stop).ConfigureAwait(false);
                return job.ModelEventId;
        }
    }

    private static async Task StoreEndAsync(
        IServiceProvider services, IDeviceModelJobStore store, DeviceModelJob job, Guid? modelEventId, CancellationToken stop)
    {
        if (job.Kind == DeviceModelJobKinds.Redescribe)
        {
            await store.TryCompleteAsync(job.Id, job.Attempts, DeviceModelJobStates.Failed, HandlerFailed, null, stop).ConfigureAwait(false);
            return;
        }

        var complete = () => store.TryCompleteAsync(job.Id, job.Attempts, DeviceModelJobStates.Done, null, modelEventId, stop);
        if (job.Kind == DeviceModelJobKinds.Collapse)
        {
            await services.GetRequiredService<ICollapseStuckAlerts>().StoreAsync(job, null, complete, stop).ConfigureAwait(false);
            return;
        }

        await complete().ConfigureAwait(false);
    }

    private async Task StoreFailureAsync(
        IServiceProvider services, IDeviceModelJobStore store, DeviceModelJob job, Exception exception, CancellationToken stop)
    {
        if (job.Kind == DeviceModelJobKinds.Redescribe)
        {
            LogJobFailed(logger, exception, job.Kind, job.Id, job.Attempts);
            var reason = exception is NotSupportedException ? "not-supported" : HandlerFailed;
            await store.TryCompleteAsync(job.Id, job.Attempts, DeviceModelJobStates.Failed, reason, null, stop).ConfigureAwait(false);
            return;
        }

        var delay = RetryDelay(job.Attempts);
        LogJobTriedAgain(logger, exception, job.Kind, job.Id, job.Attempts, delay);
        var retry = () => store.ScheduleRetryAsync(job.Id, job.Attempts, delay, stop);
        if (job.Kind == DeviceModelJobKinds.Collapse)
        {
            await services.GetRequiredService<ICollapseStuckAlerts>().StoreAsync(job, exception.Message, retry, stop).ConfigureAwait(false);
            return;
        }

        await retry().ConfigureAwait(false);
    }

    private static TimeSpan RetryDelay(int attempts) => TimeSpan.FromSeconds(Math.Min(3600, 5 * Math.Pow(2, Math.Min(attempts, 10))));

    [LoggerMessage(Level = LogLevel.Warning, Message = "The {Kind} job {JobId} of the device model failed on attempt {Attempt}.")]
    private static partial void LogJobFailed(ILogger logger, Exception exception, string kind, Guid jobId, int attempt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The {Kind} job {JobId} of the device model failed on attempt {Attempt}. It is tried again in {Delay}.")]
    private static partial void LogJobTriedAgain(ILogger logger, Exception exception, string kind, Guid jobId, int attempt, TimeSpan delay);
}
