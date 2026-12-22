using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Cluster;
using Reeve.Infrastructure.Plugins.Runtime;

namespace Reeve.Infrastructure.Plugins.Cluster;

public interface IPluginInstanceConvergence
{
    Task RunAsync(IGeneration generation, bool membershipChanged, CancellationToken superseded);
}

internal sealed class PluginInstanceConvergence(
    IPluginInstanceRefusals refusals,
    PluginRuntimeRecords runtimeRecords,
    IOptions<PluginsOptions> options,
    TimeProvider timeProvider,
    ILogger<PluginInstanceConvergence> logger,
    IHostApplicationLifetime lifetime) : IPluginInstanceConvergence
{
    public const string AggregateType = "plugin_instance";

    public async Task RunAsync(IGeneration generation, bool membershipChanged, CancellationToken superseded)
    {
        try
        {
            using var interrupted = CancellationTokenSource.CreateLinkedTokenSource(superseded, lifetime.ApplicationStopping);
            if (!await runtimeRecords.WaitForBootAsync(interrupted.Token).ConfigureAwait(false))
                return;

            if (membershipChanged)
                runtimeRecords.NoteTargetableMayHaveChanged();

            var state = generation.Get<PluginInstanceState>(AggregateType);
            await DeferredWorkRetry.RunAsync(_ => WalkAsync(state, interrupted.Token), options.Value, timeProvider, interrupted.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (superseded.IsCancellationRequested || lifetime.ApplicationStopping.IsCancellationRequested)
        {
        }
    }

    private async Task<bool> WalkAsync(PluginInstanceState state, CancellationToken interrupted)
    {
        try
        {
            await refusals.SettleAsync(state.Rows, interrupted).ConfigureAwait(false);
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Re-checking which plugin instances cannot run in a pool failed; trying again later.");
            return true;
        }
    }
}
