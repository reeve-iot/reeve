using Reeve.Contracts;

namespace Reeve.Application.Utility;

public interface IUtilityAggregationService
{
    Task<UtilityAggregationResponse> GetAggregationAsync(Guid userId, UtilityAggregationRequest request, CancellationToken ct = default);
    Task<HomeUseResponse> GetHomeUseAsync(Guid userId, DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken ct = default);
}
