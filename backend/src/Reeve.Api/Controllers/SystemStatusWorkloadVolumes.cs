using Reeve.Contracts;

namespace Reeve.Api.Controllers;

/// <summary>Reads the live volume status of every workload for the System status workloads box.</summary>
/// <remarks>The reads run one after another in a scope of their own, because they share its DbContext. They run
/// under one deadline, and the response does not wait past it even for a read that ignores cancellation: that read
/// is abandoned with its scope. One read runs at a time: a request that finds one running, or one abandoned that has
/// not returned, reads nothing. A workload whose read fails or is cut off is reported on its own row instead of
/// blanking the box.</remarks>
public sealed class SystemStatusWorkloadVolumes(IServiceScopeFactory scopes, TimeProvider time, ILogger<SystemStatusWorkloadVolumes> logger)
{
    internal static readonly TimeSpan Budget = TimeSpan.FromSeconds(10);
    internal const string NotReadInTime = "Volume status was not read in time.";
    internal const string NotRead = "Volume status could not be read.";

    private readonly SemaphoreSlim reading = new(1, 1);
    private Task abandoned = Task.CompletedTask;

    internal Task AbandonedReadForTest => Volatile.Read(ref abandoned);

    public async Task<IReadOnlyList<SystemWorkloadVolumeDetail>> ReadAsync(IReadOnlyList<Guid> instanceIds, CancellationToken cancellationToken)
    {
        if (!reading.Wait(0))
        {
            logger.LogDebug("System status does not read workload volume status: another read is running or has not returned since its deadline.");
            return instanceIds.Select(instanceId => Unread(instanceId, NotReadInTime)).ToArray();
        }

        var scope = scopes.CreateAsyncScope();
        Task? current = null;
        try
        {
            var reader = scope.ServiceProvider.GetRequiredService<ISystemStatusWorkloadVolumeStatusReader>();
            using var deadline = new CancellationTokenSource(Budget, time);
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
            var details = new List<SystemWorkloadVolumeDetail>();
            foreach (var instanceId in instanceIds)
            {
                if (deadline.IsCancellationRequested)
                {
                    details.Add(Unread(instanceId, NotReadInTime));
                    continue;
                }

                try
                {
                    var read = reader.ReadVolumeStatusAsync(instanceId, bounded.Token);
                    current = read;
                    var result = await read.WaitAsync(bounded.Token);
                    if (result is not null)
                        details.Add(new SystemWorkloadVolumeDetail(instanceId, result.ProviderApplicable, result.Volumes, result.Message));
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
                {
                    if (deadline.IsCancellationRequested)
                    {
                        details.Add(Unread(instanceId, NotReadInTime));
                        continue;
                    }

                    logger.LogWarning(exception, "System status could not read the volume status of workload {InstanceId}.", instanceId);
                    details.Add(Unread(instanceId, NotRead));
                }
            }

            if (deadline.IsCancellationRequested)
                logger.LogWarning("System status stopped reading workload volume status after {Budget}.", Budget);
            return details;
        }
        finally
        {
            if (current is { IsCompleted: false } stuck)
                Volatile.Write(ref abandoned, ReleaseWhenReturnedAsync(stuck, scope));
            else
                await ReleaseAsync(scope);
        }
    }

    private async Task ReleaseWhenReturnedAsync(Task stuck, AsyncServiceScope scope)
    {
        try
        {
            await stuck;
        }
        catch (Exception exception)
        {
            logger.LogDebug(exception, "A workload volume status read abandoned at the deadline ended with an error.");
        }
        finally
        {
            await ReleaseAsync(scope);
        }
    }

    private async Task ReleaseAsync(AsyncServiceScope scope)
    {
        try
        {
            await scope.DisposeAsync();
        }
        finally
        {
            reading.Release();
        }
    }

    private static SystemWorkloadVolumeDetail Unread(Guid instanceId, string message) =>
        new(instanceId, ProviderAvailable: true, [], message);
}
