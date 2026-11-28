using Reeve.Application.Telemetry;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Infrastructure.Automations.Seams;

public sealed class MeteredWorkflowClusterSignal(IWorkflowClusterSignal inner, DomainMetrics metrics)
    : IWorkflowClusterSignal
{
    public async Task PublishAsync(
        string channel, Guid id, string? payload = null, CancellationToken cancellationToken = default)
    {
        await inner.PublishAsync(channel, id, payload, cancellationToken).ConfigureAwait(false);
        metrics.RecordClusterBusPublished(channel);
    }

    public IDisposable Subscribe(string channel, Func<Guid, string?, CancellationToken, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return inner.Subscribe(channel, (id, messagePayload, cancellationToken) =>
        {
            metrics.RecordClusterBusReceived(channel);
            return handler(id, messagePayload, cancellationToken);
        });
    }
}
