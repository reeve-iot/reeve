namespace Reeve.Application.Analytics;

public interface IAnalyticsSourceSelector
{
    AnalyticsSource ChooseSource(DateTimeOffset rangeStart, DateTimeOffset rangeEnd);
}
