using Orleans;

namespace Reeve.Infrastructure.BusinessEvents;

[GenerateSerializer]
[Alias("reeve.events.BusinessEventDelivery")]
internal enum BusinessEventDelivery
{
    Stored,
    Direct,
}

[GenerateSerializer]
[Alias("reeve.events.BusinessEventEnvelope")]
internal sealed record BusinessEventEnvelope(
    [property: Id(0)] Guid Id,
    [property: Id(1)] string Type,
    [property: Id(2)] string Payload,
    [property: Id(3)] BusinessEventDelivery Delivery);
