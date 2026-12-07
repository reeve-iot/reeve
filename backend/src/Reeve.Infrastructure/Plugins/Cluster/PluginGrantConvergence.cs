using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Bootstrap;
using Reeve.Cluster;
using Reeve.Infrastructure.Plugins.Runtime;

namespace Reeve.Infrastructure.Plugins.Cluster;

public interface IPluginGrantConvergence
{
    Task RunAsync(IGeneration generation, CancellationToken superseded);
}

internal sealed partial class PluginGrantConvergence(
    PluginGrantReconciler grantReconciler,
    PluginRuntimeRecords runtimeRecords,
    ISafeModeState safeMode,
    IOptions<PluginsOptions> options,
    TimeProvider timeProvider,
    ILogger<PluginGrantConvergence> logger,
    IHostApplicationLifetime lifetime) : IPluginGrantConvergence
{
    public const string AggregateType = "plugin_grant";

    public async Task RunAsync(IGeneration generation, CancellationToken superseded)
    {
        if (safeMode.IsActive)
        {
            LogPluginGrantConvergenceSafeMode(logger, generation.Head);
            return;
        }

        try
        {
            using var interrupted = CancellationTokenSource.CreateLinkedTokenSource(superseded, lifetime.ApplicationStopping);
            if (!await runtimeRecords.WaitForBootAsync(interrupted.Token).ConfigureAwait(false))
                return;
            grantReconciler.ResetRecoveryBackoffs();

            var store = new GenerationPluginGrantStore(generation.Get<PluginGrantState>(AggregateType));
            await DeferredWorkRetry.RunAsync(_ => WalkAsync(store, interrupted.Token), options.Value, timeProvider, interrupted.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (superseded.IsCancellationRequested || lifetime.ApplicationStopping.IsCancellationRequested)
        {
        }
    }

    private async Task<bool> WalkAsync(GenerationPluginGrantStore store, CancellationToken interrupted)
    {
        interrupted.ThrowIfCancellationRequested();
        try
        {
            return (await grantReconciler.PassAsync(store, interrupted).ConfigureAwait(false)).Unsettled;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Plugin grant convergence: re-checking the running instances failed; trying again later.");
            return true;
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin grant convergence: safe mode is active, so generation head {Head} is not applied.")]
    private static partial void LogPluginGrantConvergenceSafeMode(ILogger logger, long head);
}
