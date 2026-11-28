using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Cluster.OwnedUnits;

public sealed class PluginArtifactStoreOwnedUnit(
    PluginArtifactStoreReconciler reconciler,
    ILogger<PluginArtifactStoreOwnedUnit> logger) : IOwnedUnit
{
    public const string Key = "plugin-artifact-store";

    private static readonly TimeSpan Interval = TimeSpan.FromHours(6);

    private CancellationTokenSource? cts;
    private Task? loop;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (loop is not null)
        {
            return Task.CompletedTask;
        }

        cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = cts.Token;
        loop = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(Interval);
            do
            {
                try { await reconciler.RunCycleAsync(token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception ex) { logger.LogError(ex, "Plugin artifact store reconcile tick failed."); }
            } while (await timer.WaitForNextTickAsync(token));
        }, token);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (cts is null)
        {
            return;
        }

        await cts.CancelAsync();
        if (loop is not null)
        {
            try { await loop; } catch (OperationCanceledException) { }
        }

        cts.Dispose();
        cts = null;
        loop = null;
    }
}
