using Reeve.Contracts;

namespace Reeve.Application.Utility;

public interface IUtilityMeterService
{
    Task<IReadOnlyCollection<UtilityMeterResponse>> GetMetersAsync(Guid userId, CancellationToken ct = default);

    Task<UtilityMeterResponse> GetMeterAsync(Guid userId, Guid meterId, CancellationToken ct = default);

    Task<UtilityMeterResponse> CreateMeterAsync(Guid userId, CreateUtilityMeterRequest request, CancellationToken ct = default);

    Task<UtilityMeterResponse> UpdateMeterAsync(Guid userId, Guid meterId, UpdateUtilityMeterRequest request, CancellationToken ct = default);

    Task DeleteMeterAsync(Guid userId, Guid meterId, CancellationToken ct = default);

    Task<IReadOnlyCollection<AvailableMeterPropertyResponse>> GetAvailablePropertiesAsync(Guid userId, CancellationToken ct = default);

    Task<MainMeterDevicesResponse> GetMainMeterDevicesAsync(Guid userId, CancellationToken ct = default);
}
