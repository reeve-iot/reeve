using Reeve.Contracts;

namespace Reeve.Application.Analytics;

public interface IAnalyticsService
{
    Task<IReadOnlyCollection<NumericDevicePropertyResponse>> GetNumericPropertiesAsync(
        Guid userId, CancellationToken ct = default);

    Task<HistoricalChartResponse> GetChartDataAsync(
        Guid userId, HistoricalChartRequest request, CancellationToken ct = default);

    Task<StatisticsResponse> GetStatisticsAsync(
        Guid userId, StatisticsRequest request, CancellationToken ct = default);
}
