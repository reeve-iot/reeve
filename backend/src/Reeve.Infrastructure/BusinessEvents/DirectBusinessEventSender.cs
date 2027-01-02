using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Infrastructure.BusinessEvents;

internal sealed partial class DirectBusinessEventSender(IBackendCluster cluster, ILogger<DirectBusinessEventSender> logger)
{
    public async Task SendAsync(BusinessEventEnvelope envelope)
    {
        try
        {
            await cluster.Grains.GetGrain<IBusinessEventPublisherGrain>(0).Publish(envelope).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogNotDelivered(logger, exception, envelope.Type);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The direct business event {Type} did not reach all who follow it and is not sent again.")]
    private static partial void LogNotDelivered(ILogger logger, Exception exception, string type);
}
