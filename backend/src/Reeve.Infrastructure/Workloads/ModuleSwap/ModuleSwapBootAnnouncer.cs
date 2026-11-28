using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;

namespace Reeve.Infrastructure.Workloads.ModuleSwap;

public sealed class ModuleSwapBootAnnouncer(
    IModuleSwapReporter reporter,
    PluginRuntimeRecords records,
    PluginStartupState startup,
    ILogger<ModuleSwapBootAnnouncer> logger) : IHostedService
{
    private readonly CancellationTokenSource _stopping = new();
    private Task _announce = Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _announce = Task.Run(() => AnnounceWhenSettledAsync(_stopping.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        try
        {
            await _announce.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task AnnounceWhenSettledAsync(CancellationToken stopping)
    {
        try
        {
            await startup.WaitSettledAsync(stopping).ConfigureAwait(false);
            records.MarkBootFinished();
            await reporter.AnnounceAllLoadedAsync(stopping).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Announcing what this replica loaded at boot failed; a peer's nudge or the next change announces it.");
        }
    }
}
