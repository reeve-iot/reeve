using Orleans;
using Orleans.Concurrency;

namespace Reeve.Infrastructure.BusinessEvents;

[Alias("reeve.events.IBusinessEventPublisherGrain")]
internal interface IBusinessEventPublisherGrain : IGrainWithIntegerKey
{
    [Alias("Publish")]
    Task Publish(BusinessEventEnvelope envelope);
}

[StatelessWorker]
internal sealed class BusinessEventPublisherGrain : Grain, IBusinessEventPublisherGrain
{
    public Task Publish(BusinessEventEnvelope envelope) =>
        BusinessEventChannel.Writer<BusinessEventEnvelope>(ServiceProvider).Publish(envelope);
}
