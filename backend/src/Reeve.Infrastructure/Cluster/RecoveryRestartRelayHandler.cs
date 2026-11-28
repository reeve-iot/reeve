using Microsoft.Extensions.Hosting;
using Reeve.Application.Abstractions;

namespace Reeve.Infrastructure.Cluster;

public sealed class RecoveryRestartRelayHandler(
    RecoveryRestartCoordinator coordinator,
    IReplicaRequestRelay relay) : IHostedService, IDisposable
{
    private IDisposable? registration;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        registration = relay.Handle(RecoveryRestartCoordinator.RestartRequestKind, coordinator.HandleRestartRequestAsync);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public void Dispose()
    {
        registration?.Dispose();
        registration = null;
    }
}
