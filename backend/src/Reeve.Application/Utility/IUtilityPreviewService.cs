using Reeve.Contracts;

namespace Reeve.Application.Utility;

public interface IUtilityPreviewService
{
    Task<ManualFormulaPreviewResponse> ManualPreviewAsync(Guid userId, ManualFormulaPreviewRequest request, CancellationToken ct = default);

    Task<HistoricalSensorPreviewResponse> HistoricalPreviewAsync(Guid userId, HistoricalSensorPreviewRequest request, CancellationToken ct = default);
}
