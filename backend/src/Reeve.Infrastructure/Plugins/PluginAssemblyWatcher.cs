using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.Plugins;

public sealed partial class PluginAssemblyWatcher(
    IPluginInstanceManager pluginInstanceManager,
    IPluginAssemblyChangeStore changeStore,
    IOptions<PluginsOptions> options,
    ILogger<PluginAssemblyWatcher> logger) : BackgroundService
{
    private const int MinIntervalSeconds = 10;

    private readonly Dictionary<string, HashedStamp> hashed = new(StringComparer.Ordinal);

    internal TimeSpan FullRehashInterval { get; init; } = TimeSpan.FromHours(1);

    internal TimeProvider Time { get; init; } = TimeProvider.System;

    internal int EffectiveIntervalSeconds { get; private set; }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        var configuredInterval = options.Value.AssemblyWatch.IntervalSeconds;
        if (configuredInterval < MinIntervalSeconds)
        {
            logger.LogWarning(
                "Plugins:AssemblyWatch:IntervalSeconds is configured to {ConfiguredSeconds}s, which is below the minimum of {MinSeconds}s. Clamping to {ClampedSeconds}s.",
                configuredInterval, MinIntervalSeconds, MinIntervalSeconds);
            EffectiveIntervalSeconds = MinIntervalSeconds;
        }
        else
        {
            EffectiveIntervalSeconds = configuredInterval;
        }

        return base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var effectiveInterval = EffectiveIntervalSeconds;

        LogPluginAssemblyWatcherStartedCheckIntervalS(logger, effectiveInterval);

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(effectiveInterval));

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await RunWatchTickAsync(stoppingToken);
        }
    }

    internal async Task RunWatchTickAsync(CancellationToken cancellationToken)
    {
        var distinctPaths = GetDistinctLoadedAssemblyPaths().ToList();
        ForgetUnloaded(distinctPaths);

        foreach (var assemblyPath in distinctPaths)
        {
            if (cancellationToken.IsCancellationRequested)
                break;

            try
            {
                var loadedSha = pluginInstanceManager.GetLoadedAssemblySha(assemblyPath);
                if (loadedSha is null)
                {
                    continue;
                }

                var diskSha = await DiskShaAsync(assemblyPath, loadedSha, cancellationToken);
                if (diskSha is null)
                    continue;

                if (!string.Equals(diskSha, loadedSha, StringComparison.OrdinalIgnoreCase))
                {
                    changeStore.SetPendingSha(assemblyPath, diskSha);
                    LogAssemblyChangeDetectedLoadedDisk(logger, assemblyPath, loadedSha, diskSha);
                }
                else
                {
                    changeStore.ClearPendingSha(assemblyPath);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Error checking assembly {AssemblyPath} for changes.", assemblyPath);
            }
        }
    }

    private async Task<string?> DiskShaAsync(string assemblyPath, string loadedSha, CancellationToken cancellationToken)
    {
        long length;
        DateTime lastWriteUtc;
        try
        {
            var info = new FileInfo(assemblyPath);
            length = info.Length;
            lastWriteUtc = info.LastWriteTimeUtc;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            hashed.Remove(assemblyPath);
            return await ComputeSha256Async(assemblyPath, cancellationToken);
        }

        var now = Time.GetUtcNow();
        var sameStamp = hashed.TryGetValue(assemblyPath, out var known)
            && known.Length == length && known.LastWriteUtc == lastWriteUtc;
        if (sameStamp && known!.Settled && known.LoadedSha == loadedSha && now - known.HashedAt < FullRehashInterval)
            return known.Sha;

        var sha = await ComputeSha256Async(assemblyPath, cancellationToken);
        if (sha is null)
            hashed.Remove(assemblyPath);
        else
            hashed[assemblyPath] = new HashedStamp(length, lastWriteUtc, now, sha, loadedSha, Settled: sameStamp);
        return sha;
    }

    private void ForgetUnloaded(List<string> loadedPaths)
    {
        if (hashed.Count == 0)
            return;

        var loaded = new HashSet<string>(loadedPaths, StringComparer.Ordinal);
        foreach (var path in hashed.Keys.Where(path => !loaded.Contains(path)).ToList())
            hashed.Remove(path);
    }

    private sealed record HashedStamp(long Length, DateTime LastWriteUtc, DateTimeOffset HashedAt, string Sha, string LoadedSha, bool Settled);

    private IEnumerable<string> GetDistinctLoadedAssemblyPaths()
        => pluginInstanceManager.GetLoadedAssemblyPaths();

    internal static Task<string?> ComputeSha256Async(string assemblyPath, CancellationToken cancellationToken)
        => PluginAssemblyShaHasher.TryComputeAsync(assemblyPath, cancellationToken);

    [LoggerMessage(Level = LogLevel.Information, Message = "PluginAssemblyWatcher started. Check interval: {IntervalSeconds}s.")]
    private static partial void LogPluginAssemblyWatcherStartedCheckIntervalS(ILogger logger, int intervalSeconds);

    [LoggerMessage(Level = LogLevel.Information, Message = "Assembly change detected for {AssemblyPath}: loaded={LoadedSha}, disk={DiskSha}.")]
    private static partial void LogAssemblyChangeDetectedLoadedDisk(ILogger logger, string assemblyPath, string loadedSha, string diskSha);
}
