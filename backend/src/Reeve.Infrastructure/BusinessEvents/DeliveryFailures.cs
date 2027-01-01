namespace Reeve.Infrastructure.BusinessEvents;

internal sealed class DeliveryFailures(IReadOnlyList<Exception> failures)
{
    private const string Unconfirmed = "It did not confirm that it handled the event.";

    public static DeliveryFailures None { get; } = new([]);

    public static DeliveryFailures Of(Exception exception) =>
        new(exception is AggregateException several ? several.Flatten().InnerExceptions : [exception]);

    public string ReasonFor(string domain) =>
        failures.OfType<BusinessEventDeliveryException>().FirstOrDefault(failure => failure.Domain == domain)?.Message
        ?? failures.FirstOrDefault(failure => failure is not BusinessEventDeliveryException)?.GetBaseException().Message
        ?? Unconfirmed;
}
