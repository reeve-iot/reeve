using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions.Devices;

namespace Reeve.Infrastructure.Devices;

public interface IInstanceSourceReader
{
    Task<IReadOnlyCollection<string>> ReadExternalIdsAsync(Guid pluginInstanceId, CancellationToken cancellationToken);
}

public sealed class EfInstanceSourceReader(IServiceScopeFactory scopeFactory) : IInstanceSourceReader
{
    public async Task<IReadOnlyCollection<string>> ReadExternalIdsAsync(Guid pluginInstanceId, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await dbContext.DeviceSources.AsNoTracking()
            .Where(source => source.PluginInstanceId == pluginInstanceId)
            .Select(source => source.ExternalId)
            .ToListAsync(cancellationToken);
    }
}

public sealed partial class SourceRemovalNotifier(
    IPluginInstanceManager plugins,
    IInstanceSourceReader sourceReader,
    IHostApplicationLifetime lifetime,
    TimeProvider time,
    ILogger<SourceRemovalNotifier> logger) : ISourceRemovalNotifier
{
    public static readonly TimeSpan DeliveryBound = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan DescribeBound = TimeSpan.FromSeconds(2);

    private readonly ConcurrentDictionary<Task, byte> inFlight = new();

    public void Notify(IReadOnlyCollection<RemovedDeviceSource> removed, Guid? actorUserId)
    {
        try
        {
            foreach (var group in removed.GroupBy(source => source.PluginInstanceId))
            {
                var plugin = plugins.GetPlugin(group.Key);
                if (plugin is null)
                {
                    if (logger.IsEnabled(LogLevel.Information))
                    {
                        var loggedCount = group.Count();
                        LogInstanceNotRunningHere(logger, group.Key, loggedCount);
                    }
                    continue;
                }

                if (PluginCapabilities.Of<IDeviceSourceRemovalHandler>(plugin) is not { } handler)
                {
                    continue;
                }

                var removedIds = group.Select(source => source.ExternalId).Distinct(StringComparer.Ordinal).ToList();
                var instanceId = group.Key;
                Task work;
                using (ExecutionContext.SuppressFlow())
                {
                    work = Task.Run(() => DeliverAsync(instanceId, handler, removedIds, actorUserId));
                }

                inFlight[work] = 0;
                _ = work.ContinueWith(done => inFlight.TryRemove(done, out _), TaskScheduler.Default);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The removal of {Count} device sources could not be handed to their plugins.", removed.Count);
        }
    }

    public async Task<string?> DescribeAsync(RemovedDeviceSource source, CancellationToken cancellationToken)
    {
        if (PluginCapabilities.Of<IDeviceSourceRemovalHandler>(plugins.GetPlugin(source.PluginInstanceId)) is IAsyncSourceRemovalDescriber describer)
        {
            return await DescribeThroughAsync(describer, source, cancellationToken).ConfigureAwait(false);
        }

        Task<string?> call;
        using (ExecutionContext.SuppressFlow())
        {
            call = Task.Run(() => SourceRemovalNotices.Describe(plugins, source.PluginInstanceId, source.ExternalId, logger), CancellationToken.None);
        }

        try
        {
            return await call.WaitAsync(DescribeBound, time, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            logger.LogWarning("Plugin instance {InstanceId} did not describe the removal of source {SourceId} within {Bound}; no notice is shown for it.",
                source.PluginInstanceId, source.ExternalId, DescribeBound);
            return null;
        }
    }

    private async Task<string?> DescribeThroughAsync(IAsyncSourceRemovalDescriber describer, RemovedDeviceSource source, CancellationToken cancellationToken)
    {
        using var bound = new CancellationTokenSource(DescribeBound, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(bound.Token, cancellationToken);
        try
        {
            return await SourceRemovalNotices.DescribeAsync(describer, source.PluginInstanceId, source.ExternalId, logger, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (bound.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Plugin instance {InstanceId} did not describe the removal of source {SourceId} within {Bound}; no notice is shown for it.",
                source.PluginInstanceId, source.ExternalId, DescribeBound);
            return null;
        }
    }

    internal async Task WhenIdleAsync()
    {
        while (!inFlight.IsEmpty)
        {
            await Task.WhenAll(inFlight.Keys).ConfigureAwait(false);
            await Task.Yield();
        }
    }

    private async Task DeliverAsync(Guid instanceId, IDeviceSourceRemovalHandler handler, IReadOnlyList<string> removedIds, Guid? actorUserId)
    {
        using var bound = new CancellationTokenSource(DeliveryBound, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(bound.Token, lifetime.ApplicationStopping);
        try
        {
            var remaining = await sourceReader.ReadExternalIdsAsync(instanceId, linked.Token).ConfigureAwait(false);
            var call = handler.OnSourcesRemovedAsync(new DeviceSourcesRemovedNotice(removedIds, remaining, actorUserId), linked.Token);
            if (await Task.WhenAny(call, Task.Delay(Timeout.Infinite, linked.Token)).ConfigureAwait(false) != call)
            {
                logger.LogWarning("Plugin instance {InstanceId} did not finish its removal notice for sources {SourceIds} removed by {ActorUserId} ({Reason}); not waiting for it.",
                    instanceId, string.Join(", ", removedIds), actorUserId, lifetime.ApplicationStopping.IsCancellationRequested ? "host stopping" : "timed out");
                _ = call.ContinueWith(static t => t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
                return;
            }

            await call.ConfigureAwait(false);
            LogInstanceToldOfRemoval(logger, instanceId, removedIds.Count);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            logger.LogWarning("The removal notice for plugin instance {InstanceId} (sources {SourceIds} removed by {ActorUserId}) was cut short ({Reason}).",
                instanceId, string.Join(", ", removedIds), actorUserId, lifetime.ApplicationStopping.IsCancellationRequested ? "host stopping" : "timed out");
        }
        catch (Exception ex)
        {
            logger.LogWarning("Plugin instance {InstanceId} failed to handle the removal of sources {SourceIds} by {ActorUserId}. Type: {ExceptionType}.",
                instanceId, string.Join(", ", removedIds), actorUserId, ex.GetType().Name);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin instance {InstanceId} is not running on this replica; it was not told of the removal of {Count} sources.")]
    private static partial void LogInstanceNotRunningHere(ILogger logger, Guid instanceId, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin instance {InstanceId} was told of the removal of {Count} sources.")]
    private static partial void LogInstanceToldOfRemoval(ILogger logger, Guid instanceId, int count);
}
