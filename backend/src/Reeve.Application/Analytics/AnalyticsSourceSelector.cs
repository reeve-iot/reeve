namespace Reeve.Application.Analytics;

public sealed class AnalyticsSourceSelector : IAnalyticsSourceSelector
{
    private readonly TimeSpan _routingThreshold;

    public AnalyticsSourceSelector(TimeSpan routingThreshold)
    {
        if (routingThreshold <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(
                nameof(routingThreshold),
                routingThreshold,
                "Routing threshold must be positive.");

        _routingThreshold = routingThreshold;
    }

    public AnalyticsSource ChooseSource(DateTimeOffset rangeStart, DateTimeOffset rangeEnd)
    {
        if (rangeEnd < rangeStart)
            throw new ArgumentException(
                "rangeEnd must be greater than or equal to rangeStart.",
                nameof(rangeEnd));

        var width = rangeEnd - rangeStart;
        return width <= _routingThreshold
            ? AnalyticsSource.Raw
            : AnalyticsSource.HourlyAggregate;
    }
}
