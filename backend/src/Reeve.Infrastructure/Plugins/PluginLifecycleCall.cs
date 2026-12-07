using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginLifecycleOverrunException(string member, Task abandoned)
    : TimeoutException($"The plugin's {member} did not return within its {PluginLifecycleCall.Budget.TotalSeconds:0} s bound.")
{
    internal Task Abandoned { get; } = abandoned;
}

internal static class PluginLifecycleCall
{
    internal static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);

    internal static readonly TimeSpan Floor = TimeSpan.FromSeconds(1);

    internal static async Task RunAsync(
        Func<CancellationToken, Task> call, string member, TimeSpan budget, TimeProvider time,
        ILogger logger, string owner, Action<Task>? onAbandoned = null, CancellationToken cancellationToken = default)
    {
        var callCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var running = Task.Run(() => call(callCancellation.Token), CancellationToken.None);
        try
        {
            await running.WaitAsync(budget > Floor ? budget : Floor, time, CancellationToken.None).ConfigureAwait(false);
        }
        catch (TimeoutException) when (!running.IsCompleted)
        {
            var cancelling = callCancellation.CancelAsync();
            _ = Task.WhenAll(running, cancelling).ContinueWith(
                _ =>
                {
                    callCancellation.Dispose();
                    logger.LogWarning(running.Exception?.GetBaseException(),
                        "The abandoned {Member} of {Owner} has ended ({Status}).", member, owner, running.Status);
                },
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            onAbandoned?.Invoke(running);
            throw new PluginLifecycleOverrunException(member, running);
        }
    }

    internal static Task DisposeOnceEnded(
        Task abandoned, IAsyncDisposable plugin, Func<CancellationToken, Task>? stopAfterLateStart, TimeProvider time,
        ILogger logger, string owner) =>
        abandoned.ContinueWith(
            async ended =>
            {
                if (stopAfterLateStart is not null && ended.IsCompletedSuccessfully)
                    await RunToItsEndAsync(stopAfterLateStart, "StopAsync", time, logger, owner).ConfigureAwait(false);
                await RunToItsEndAsync(_ => plugin.DisposeAsync().AsTask(), "DisposeAsync", time, logger, owner)
                    .ConfigureAwait(false);
            },
            CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();

    private static async Task RunToItsEndAsync(
        Func<CancellationToken, Task> call, string member, TimeProvider time, ILogger logger, string owner)
    {
        Task? stillRunning = null;
        try
        {
            await RunAsync(call, member, Budget, time, logger, owner, cancellationToken: CancellationToken.None).ConfigureAwait(false);
        }
        catch (PluginLifecycleOverrunException overrun)
        {
            logger.LogWarning(overrun, "The {Member} of {Owner} after its abandoned call ended has not returned.", member, owner);
            stillRunning = overrun.Abandoned;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The {Member} of {Owner} after its abandoned call ended threw.", member, owner);
        }

        if (stillRunning is not null)
            await stillRunning.ContinueWith(static _ => { }, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default).ConfigureAwait(false);
    }
}

internal sealed class PluginAbandonedCalls
{
    private readonly ConcurrentDictionary<Guid, Task> pending = new();

    internal void Track(Guid instanceId, Task call)
    {
        var settled = call.ContinueWith(static _ => { }, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        var current = pending.AddOrUpdate(instanceId, settled, (_, earlier) => Task.WhenAll(earlier, settled));
        _ = current.ContinueWith(_ => pending.TryRemove(KeyValuePair.Create(instanceId, current)), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    internal bool IsPending(Guid instanceId) => pending.TryGetValue(instanceId, out var call) && !call.IsCompleted;

    internal Task Settled(Guid instanceId) => pending.TryGetValue(instanceId, out var call) ? call : Task.CompletedTask;
}
