using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Runtime;

namespace Reeve.Infrastructure.Plugins.Cluster;

public interface IPluginInstanceConvergence
{
    Task<bool> RunAsync(PluginConfig config, CancellationToken superseded);
}

internal sealed class PluginInstanceConvergence(
    IPluginInstanceRefusals refusals,
    PluginRuntimeRecords runtimeRecords,
    ILogger<PluginInstanceConvergence> logger) : IPluginInstanceConvergence
{
    private PluginInstanceState? announced;

    public async Task<bool> RunAsync(PluginConfig config, CancellationToken superseded)
    {
        if (!await runtimeRecords.WaitForBootAsync(superseded).ConfigureAwait(false))
            return true;

        if (config.Instances.MembershipDiffers(announced))
        {
            runtimeRecords.NoteTargetableMayHaveChanged();
            announced = config.Instances;
        }

        try
        {
            await refusals.SettleAsync(config.Instances.Rows, superseded).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Re-checking which plugin instances cannot run in a pool failed; trying again later.");
            return false;
        }
    }
}
