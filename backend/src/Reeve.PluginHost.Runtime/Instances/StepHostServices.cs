using Reeve.PluginHost.Facade;

namespace Reeve.PluginHost.Instances;

internal sealed class StepHostServices(PoolHostServices services, IDisposable? loan) : IAsyncDisposable
{
    public PoolHostServices Services => services;

    public async ValueTask DisposeAsync()
    {
        try
        {
            await services.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            loan?.Dispose();
        }
    }
}
