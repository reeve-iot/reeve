using Reeve.Infrastructure.Changes;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.BusinessEvents;

internal sealed class BusinessEventRaiser(BusinessEventRegistry registry, DirectBusinessEventSender direct, TimeProvider time)
    : IBusinessEvents
{
    public void Raise<TEvent>(ReeveDbContext db, TEvent happened)
        where TEvent : class
    {
        var type = registry.Of(typeof(TEvent));
        var now = time.GetUtcNow();
        var envelope = new BusinessEventEnvelope(
            Guid.CreateVersion7(now), type.Name, BusinessEventRegistry.Write(happened), type.Delivery);
        switch (type.Delivery)
        {
            case BusinessEventDelivery.Stored:
                db.Set<BusinessEventRow>().Add(new BusinessEventRow
                {
                    Id = envelope.Id,
                    Type = envelope.Type,
                    Payload = envelope.Payload,
                    RaisedAtUtc = now,
                });
                break;
            case BusinessEventDelivery.Direct:
                db.OnceCommitted(() => direct.SendAsync(envelope));
                break;
            default:
                throw new InvalidOperationException($"The business event {type.Name} has no known delivery.");
        }
    }
}
