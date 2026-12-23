using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;

namespace Reeve.Infrastructure.ObjectStorage.Migration;

internal sealed class ObjectStorageStateFollower(
    ObjectStorageStateCache states,
    IClusterBus bus,
    TimeProvider time,
    ILogger<ObjectStorageStateFollower> logger) : BackgroundService
{
    internal static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(5);

    private readonly Channel<bool> failures = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    public async Task AnnounceAsync()
    {
        await TryReloadAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await bus.PublishAsync(ClusterChannels.ObjectStorageStateChanged, new ClusterSignal(), CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception,
                "The other replicas were not told that the state of the file store changed; they read it with its next change.");
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var subscription = bus.Subscribe<ClusterSignal>(
            ClusterChannels.ObjectStorageStateChanged,
            (_, ct) => TryReloadAsync(ct),
            TryReloadAsync);
        try
        {
            await foreach (var _ in failures.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
            {
                await Task.Delay(RetryInterval, time, stoppingToken).ConfigureAwait(false);
                await TryReloadAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task TryReloadAsync(CancellationToken ct)
    {
        try
        {
            await states.ReloadAsync(ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (!ct.IsCancellationRequested)
        {
            logger.LogError(exception, "The state of the file store could not be read; it is read again in {RetryInterval}.", RetryInterval);
            failures.Writer.TryWrite(true);
        }
    }
}
