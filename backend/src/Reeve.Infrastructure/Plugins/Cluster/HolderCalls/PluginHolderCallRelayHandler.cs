using Microsoft.Extensions.Hosting;
using Reeve.Application.Abstractions;

namespace Reeve.Infrastructure.Plugins.Cluster.HolderCalls;

internal sealed class PluginHolderCallRelayHandler(IReplicaRequestRelay relay, PluginHolderCalls calls) : IHostedService, IDisposable
{
    private IDisposable? registration;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        registration = relay.Handle(PluginHolderCallWire.Kind, calls.HandleAsync);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public void Dispose()
    {
        registration?.Dispose();
        registration = null;
    }
}
