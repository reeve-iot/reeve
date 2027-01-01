using Orleans;

namespace Reeve.Infrastructure.BusinessEvents;

[GenerateSerializer]
[Alias("reeve.events.BusinessEventDeliveryException")]
internal sealed class BusinessEventDeliveryException : Exception
{
    public BusinessEventDeliveryException(string domain, string reason, Exception cause)
        : base(reason, cause) => Domain = domain;

    [Id(0)]
    public string Domain { get; }
}
