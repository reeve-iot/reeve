using ReeveWorkflow.Abstractions;

namespace Reeve.PluginAbstractions;

public interface ITriggerPlugin : IAsyncDisposable
{
    Task StartAsync(TriggerContext context, CancellationToken cancellationToken);
    Task StopAsync(CancellationToken cancellationToken);
}
