using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;

namespace PluginForPool;

public sealed partial class PoolFixturePlugin
{
    private async Task HolderCallAsync(Func<IPluginConnectionOwnership, string, Task> call)
    {
        if (!_config.TryGetValue("holder", out var mode))
        {
            return;
        }

        var ownership = _host.TryGet<IPluginConnectionOwnership>()!;
        var resource = Setting("holder-resource", "peer-resource");
        if (mode == "rethrow")
        {
            await call(ownership, resource);
            return;
        }

        try
        {
            await call(ownership, resource);
            Probe("holder:ok");
        }
        catch (Exception exception)
        {
            Probe($"holder:{exception.GetType().Name}:{(exception as PluginHolderUnavailableException)?.Reason}");
        }
    }
}
