using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;
using Reeve.Application.Common;

namespace Reeve.Infrastructure.Plugins;

internal static class UnloadRecheck
{
    internal static readonly TimeSpan[] DefaultSchedule =
        [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(60)];

    internal static void Schedule(
        WeakReference unloaded,
        string subject,
        ILogger logger,
        CancellationToken stopping,
        TimeProvider timeProvider,
        bool keptByDesign = false,
        string? keptReason = null,
        string version = "unknown",
        string pluginType = "unknown",
        string kind = "instance",
        IReadOnlyList<TimeSpan>? schedule = null)
    {
        if (keptByDesign)
        {
            try
            {
                logger.LogInformation("Plugin ALC ({Subject}) stays loaded by design: {Reason}.",
                    LogValue.Safe(subject), keptReason ?? "a boot-only registration remains until restart");
            }
            catch (Exception) { }
            return;
        }

        try
        {
            logger.LogDebug("Scheduled plugin ALC unload re-check for {Subject}; first check in {DelaySeconds}s.",
                LogValue.Safe(subject), (int)(schedule ?? DefaultSchedule)[0].TotalSeconds);
        }
        catch (Exception) { }

        _ = RunAsync(unloaded, subject, logger, stopping, timeProvider,
            pluginType, kind, schedule ?? DefaultSchedule, version: version);
    }

    internal static async Task RunAsync(
        WeakReference unloaded,
        string subject,
        ILogger logger,
        CancellationToken stopping,
        TimeProvider timeProvider,
        string pluginType,
        string kind,
        IReadOnlyList<TimeSpan> schedule,
        Action<int>? delayScheduled = null,
        string version = "unknown")
    {
        AlcUnloadMetrics.Started(pluginType, kind);
        try
        {
            var elapsed = TimeSpan.Zero;
            for (var checkIndex = 0; checkIndex < schedule.Count; checkIndex++)
            {
                var checkAfter = schedule[checkIndex];
                var delay = Task.Delay(checkAfter - elapsed, timeProvider, stopping);
                delayScheduled?.Invoke(checkIndex);
                await delay.ConfigureAwait(false);
                elapsed = checkAfter;
                if (stopping.IsCancellationRequested)
                    return;

                var collected = IsCollectedAfterDueGc(unloaded, logger);
                if (stopping.IsCancellationRequested)
                    return;

                if (!collected)
                    continue;

                logger.LogInformation("Re-checked unloaded plugin ALC ({Subject}). Collected: True after {ElapsedSeconds}s.",
                    LogValue.Safe(subject), (int)elapsed.TotalSeconds);
                return;
            }

            AlcUnloadMetrics.Retained(pluginType, kind);
            logger.LogWarning("Unloaded plugin ALC for plugin {PluginType} version {Version} ({Subject}) retained after {ElapsedSeconds}s.",
                LogValue.Safe(pluginType), LogValue.Safe(version), LogValue.Safe(subject), (int)elapsed.TotalSeconds);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            try { logger.LogDebug(ex, "Re-checking unloaded plugin ALC ({Subject}) failed.", LogValue.Safe(subject)); }
            catch (Exception) { }
        }
        finally
        {
            AlcUnloadMetrics.Finished(pluginType, kind);
        }
    }

    private static readonly object CollectionGate = new();
    private static int _lastForcedPassStart = -1;

    private static bool IsCollectedAfterDueGc(WeakReference unloaded, ILogger logger)
    {
        if (!unloaded.IsAlive)
            return true;
        CollectForDueRechecks(logger);
        return !unloaded.IsAlive;
    }

    private static void CollectForDueRechecks(ILogger logger)
    {
        var dueAt = GC.CollectionCount(GC.MaxGeneration);
        lock (CollectionGate)
        {
            if (_lastForcedPassStart >= dueAt) return;
            var start = GC.CollectionCount(GC.MaxGeneration);
            FrameworkTypeCaches.Release(logger);
            for (var pass = 0; pass < 3; pass++)
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: false);
                GC.WaitForPendingFinalizers();
            }
            _lastForcedPassStart = start;
        }
    }
}

public static class AlcUnloadMetrics
{
    public const string MeterName = "Reeve.Infrastructure.Plugins";

    private static readonly Meter Meter = new(MeterName);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string PluginType, string Kind), int> Unloading = new();
    private static readonly Counter<long> RetainedCounter = Meter.CreateCounter<long>("reeve_plugin_alc_retained_total");

    static AlcUnloadMetrics() => Meter.CreateObservableGauge("reeve_plugin_alc_unloading", ObserveUnloading);

    private static IEnumerable<Measurement<int>> ObserveUnloading() => Unloading.Select(entry =>
        new Measurement<int>(entry.Value,
            new KeyValuePair<string, object?>("plugin_type", entry.Key.PluginType),
            new KeyValuePair<string, object?>("kind", entry.Key.Kind)));

    internal static void Started(string pluginType, string kind) => Unloading.AddOrUpdate((pluginType, kind), 1, (_, count) => count + 1);
    internal static void Finished(string pluginType, string kind) =>
        Unloading.AddOrUpdate((pluginType, kind), 0, (_, count) => Math.Max(0, count - 1));
    internal static void Retained(string pluginType, string kind) =>
        RetainedCounter.Add(1, new KeyValuePair<string, object?>("plugin_type", pluginType), new KeyValuePair<string, object?>("kind", kind));
}
