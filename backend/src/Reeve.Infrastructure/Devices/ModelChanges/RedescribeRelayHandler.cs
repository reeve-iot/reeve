using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Devices.ModelChanges;

public sealed class RedescribeRelayHandler(IReplicaRequestRelay relay, IServiceScopeFactory scopeFactory) : IHostedService, IDisposable
{
    public const string RequestKind = "device.redescribe";
    private IDisposable? registration;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        registration = relay.Handle(RequestKind, HandleAsync);
        return Task.CompletedTask;
    }

    private async Task<string> HandleAsync(string payload, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(payload, out var jobId)) return "failed:unknown-result";
        await using var scope = scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IDeviceModelJobStore>();
        var read = await store.ReadWithRevalidationAsync(jobId, cancellationToken).ConfigureAwait(false);
        if (read?.Job is not { Kind: DeviceModelJobKinds.Redescribe } job) return "failed:plugin-not-running";
        return await scope.ServiceProvider.GetRequiredService<RedescribeJobHandler>()
            .HandlePeerAsync(job, cancellationToken).ConfigureAwait(false);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public void Dispose()
    {
        registration?.Dispose();
        registration = null;
    }
}
