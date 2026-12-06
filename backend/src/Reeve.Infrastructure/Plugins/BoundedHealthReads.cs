using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Reeve.Application.ReplicaStatus;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

internal sealed partial class BoundedHealthReads(
    Func<Guid, PluginHealthReport> read, Func<Guid, long> incarnationOf, TimeProvider time, ILogger logger)
{
    internal static readonly TimeSpan Budget = TimeSpan.FromSeconds(2);

    private readonly ConcurrentDictionary<(Guid InstanceId, long Incarnation), Task<PluginHealthReport>> reads = new();

    private readonly ConcurrentDictionary<Task<PluginHealthReport>, byte> hangsLogged = new();

    public async Task<IReadOnlyList<PluginInstanceHealthStatus>> ReadAsync(IReadOnlyCollection<Guid> instanceIds, CancellationToken cancellationToken)
    {
        DropFinishedReads();
        var started = instanceIds.Distinct().Order().Select(id => (Id: id, Read: Start(id))).ToArray();
        var awaited = started.Select(item => item.Read).Where(pending => !IsOverdue(pending)).ToArray();
        if (awaited.Length > 0)
        {
            try
            {
                await Task.WhenAll(awaited).WaitAsync(Budget, time, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
            }
        }

        return started.Select(item => Status(item.Id, Outcome(item.Id, item.Read))).ToArray();
    }

    public PluginHealthReport Read(Guid instanceId)
    {
        DropFinishedReads();
        var pending = Start(instanceId);
        if (!IsOverdue(pending))
        {
            try
            {
                pending.WaitAsync(Budget, time).Wait();
            }
            catch (AggregateException)
            {
            }
        }

        return Outcome(instanceId, pending);
    }

    private static PluginInstanceHealthStatus Status(Guid instanceId, PluginHealthReport report) =>
        new(instanceId, report.Status.ToString(), report.Message);

    private bool IsOverdue(Task<PluginHealthReport> pending) => !pending.IsCompleted && hangsLogged.ContainsKey(pending);

    private void DropFinishedReads()
    {
        foreach (var finished in reads.Where(pair => pair.Value.IsCompleted).ToArray())
            reads.TryRemove(finished);
        foreach (var returned in hangsLogged.Keys.Where(pending => pending.IsCompleted).ToArray())
            hangsLogged.TryRemove(returned, out _);
    }

    private Task<PluginHealthReport> Start(Guid instanceId)
    {
        var key = (instanceId, incarnationOf(instanceId));
        lock (reads)
        {
            if (reads.TryGetValue(key, out var pending) && !pending.IsCompleted)
                return pending;
            var next = Task.Run(() => read(instanceId));
            reads[key] = next;
            return next;
        }
    }

    private PluginHealthReport Outcome(Guid instanceId, Task<PluginHealthReport> task)
    {
        if (task.IsCompletedSuccessfully)
            return task.Result;
        if (task.IsFaulted)
        {
            var thrown = task.Exception.InnerException ?? task.Exception;
            if (logger.IsEnabled(LogLevel.Debug))
            {
                var exceptionType = thrown.GetType().Name;
                LogHealthGetterPluginInstanceThrew(logger, instanceId, exceptionType);
            }
            return new PluginHealthReport(PluginHealthStatus.Unhealthy, $"The plugin's health getter threw {thrown.GetType().Name}.", time.GetUtcNow());
        }

        if (hangsLogged.TryAdd(task, 0))
            logger.LogWarning("The health getter of plugin instance {InstanceId} has not returned within {Seconds} s.", instanceId, Budget.TotalSeconds);
        return new PluginHealthReport(PluginHealthStatus.Unhealthy,
            $"The plugin's health getter did not answer within {Budget.TotalSeconds:0} s.", time.GetUtcNow());
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "The health getter of plugin instance {InstanceId} threw {ExceptionType}.")]
    private static partial void LogHealthGetterPluginInstanceThrew(ILogger logger, Guid instanceId, string exceptionType);
}
