using Microsoft.Extensions.Hosting;
using Reeve.Application.Abstractions;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal sealed class PoolTypeForwardRelayHandler(IReplicaRequestRelay relay, PoolTypeForwardHost host) : IHostedService, IDisposable
{
    private IDisposable? registration;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        registration = relay.Handle(PoolTypeForwardWire.Kind, host.HandleAsync);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public void Dispose()
    {
        registration?.Dispose();
        registration = null;
    }
}
