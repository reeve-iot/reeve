using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Devices;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

public enum InstanceRemovalOutcome
{
    NothingToRelease,
    NotRunning,
    Released,
    Failed,
    TimedOut,
}

public interface IInstanceRemovalNotifier
{
    bool Reaches(Guid instanceId);

    bool HasSomethingToRelease(Guid instanceId);

    Task<string?> DescribeAsync(Guid instanceId, CancellationToken cancellationToken);

    Task<InstanceRemovalOutcome> NotifyAsync(Guid instanceId);
}

internal interface IAsyncInstanceRemovalDescriber
{
    Task<string?> DescribeAsync(CancellationToken cancellationToken);
}

public sealed class InstanceRemovalNotifier(
    IPluginInstanceManager plugins, TimeProvider time, ILogger<InstanceRemovalNotifier> logger) : IInstanceRemovalNotifier
{
    public static readonly TimeSpan DeliveryBound = TimeSpan.FromSeconds(15);

    public static readonly TimeSpan DescribeBound = TimeSpan.FromSeconds(2);

    public bool Reaches(Guid instanceId) => plugins.GetPlugin(instanceId) is not null;

    public bool HasSomethingToRelease(Guid instanceId) => PluginCapabilities.Has<IInstanceRemovalHandler>(plugins.GetPlugin(instanceId));

    public async Task<string?> DescribeAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        if (PluginCapabilities.Of<IInstanceRemovalHandler>(plugins.GetPlugin(instanceId)) is not IAsyncInstanceRemovalDescriber describer)
        {
            return null;
        }

        using var bound = new CancellationTokenSource(DescribeBound, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(bound.Token, cancellationToken);
        try
        {
            return SourceRemovalNotices.Shorten(await describer.DescribeAsync(linked.Token).ConfigureAwait(false));
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Plugin instance {InstanceId} did not describe its deletion; no notice is shown for it. Type: {ExceptionType}.",
                instanceId, exception.GetType().Name);
            return null;
        }
    }

    public async Task<InstanceRemovalOutcome> NotifyAsync(Guid instanceId)
    {
        if (plugins.GetPlugin(instanceId) is not { } plugin)
        {
            logger.LogWarning("Plugin instance {InstanceId} does not run; it was not told of its deletion.", instanceId);
            return InstanceRemovalOutcome.NotRunning;
        }

        if (PluginCapabilities.Of<IInstanceRemovalHandler>(plugin) is not { } handler)
        {
            return InstanceRemovalOutcome.NothingToRelease;
        }

        using var bound = new CancellationTokenSource(DeliveryBound, time);
        try
        {
            var call = handler.OnInstanceRemovingAsync(bound.Token);
            if (await Task.WhenAny(call, Task.Delay(Timeout.Infinite, bound.Token)).ConfigureAwait(false) != call)
            {
                _ = call.ContinueWith(static ended => ended.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
                return TimedOut(instanceId);
            }

            await call.ConfigureAwait(false);
            return InstanceRemovalOutcome.Released;
        }
        catch (OperationCanceledException) when (bound.IsCancellationRequested)
        {
            return TimedOut(instanceId);
        }
        catch (Exception exception)
        {
            logger.LogWarning("Plugin instance {InstanceId} failed to release what it registered outside Reeve; it is deleted anyway. Type: {ExceptionType}.",
                instanceId, exception.GetType().Name);
            return InstanceRemovalOutcome.Failed;
        }
    }

    private InstanceRemovalOutcome TimedOut(Guid instanceId)
    {
        logger.LogWarning("Plugin instance {InstanceId} did not release what it registered outside Reeve within {Bound}; it is deleted anyway.",
            instanceId, DeliveryBound);
        return InstanceRemovalOutcome.TimedOut;
    }
}
