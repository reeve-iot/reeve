using Reeve.Contracts;

namespace Reeve.Mobile.Core.Services.Onboarding;

public interface IOnboardingApiClient
{
    Task<IReadOnlyList<DeviceOnboardingOfferDto>> GetOffersAsync(CancellationToken ct = default);

    Task<DeviceOnboardingSessionDto> InitiateAsync(InitiateDeviceOnboardingRequest request, CancellationToken ct = default);

    Task<DeviceOnboardingSessionDto> CompleteAsync(CompleteDeviceOnboardingRequest request, CancellationToken ct = default);

    Task<DeviceOnboardingSessionDto> GetSessionAsync(string sessionId, CancellationToken ct = default);

    Task<DeviceOnboardingSessionDto> CancelAsync(string sessionId, CancellationToken ct = default);
}
