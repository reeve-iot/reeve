namespace Reeve.Infrastructure.BusinessEvents;

internal sealed class DeliveryFailures(IReadOnlyList<Exception> failures)
{
    private const string Unconfirmed = "It did not confirm that it handled the event.";

    public static DeliveryFailures None { get; } = new([]);

    public static DeliveryFailures Of(Exception exception) =>
        new(exception is AggregateException several ? several.Flatten().InnerExceptions : [exception]);

    public IEnumerable<Exception> OutsideHandlers =>
        failures.Where(failure => failure is not BusinessEventDeliveryException);

    public string ReasonFor(string domain) =>
        failures.OfType<BusinessEventDeliveryException>().FirstOrDefault(failure => failure.Domain == domain)?.Message
        ?? OutsideHandlers.FirstOrDefault()?.GetBaseException().Message
        ?? Unconfirmed;
}
