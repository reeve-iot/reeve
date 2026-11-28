using Reeve.Contracts;

namespace Reeve.Application.Integrations;

public interface IMatterBridgeIntegrationService
{
    Task<MatterBridgeStatusResponse> GetStatusAsync(Guid actorUserId, CancellationToken cancellationToken = default);

    Task<MatterBridgeStatusResponse> UpdateConfigAsync(Guid actorUserId, UpdateMatterBridgeConfigRequest request, CancellationToken cancellationToken = default);

    Task<MatterBridgeIdentityResponse> GetIdentityAsync(Guid actorUserId, CancellationToken cancellationToken = default);

    Task<MatterBridgeIdentityResponse> UpdateIdentityAsync(Guid actorUserId, UpdateMatterBridgeIdentityRequest request, CancellationToken cancellationToken = default);

    Task<MatterBridgeDevicesResponse> GetDevicesAsync(Guid actorUserId, CancellationToken cancellationToken = default);

    Task<MatterBridgeExposableDevice> SetDeviceExposureAsync(Guid actorUserId, Guid logicalDeviceId, UpdateMatterBridgeDeviceExposureRequest request, CancellationToken cancellationToken = default);

    Task<MatterBridgeExposableDevice> SetDeviceNameAsync(Guid actorUserId, Guid logicalDeviceId, UpdateMatterBridgeDeviceNameRequest request, CancellationToken cancellationToken = default);

    Task<MatterBridgeExposableDevice> SetDeviceOnOffKindAsync(Guid actorUserId, Guid logicalDeviceId, UpdateMatterBridgeDeviceOnOffKindRequest request, CancellationToken cancellationToken = default);

    Task<MatterBridgeScenesResponse> GetScenesAsync(Guid actorUserId, CancellationToken cancellationToken = default);

    Task<MatterBridgeExposableScene> SetSceneExposureAsync(Guid actorUserId, Guid sceneId, UpdateMatterBridgeSceneExposureRequest request, CancellationToken cancellationToken = default);

    Task ResyncExposureAsync(Guid actorUserId, CancellationToken cancellationToken = default);

    Task<MatterBridgeCommissioningStateResponse?> OpenCommissioningWindowAsync(Guid actorUserId, CancellationToken cancellationToken = default);

    Task RemoveFabricAsync(Guid actorUserId, int fabricIndex, CancellationToken cancellationToken = default);

    Task<MatterBridgeCommissioningStateResponse?> RotatePairingCodeAsync(Guid actorUserId, CancellationToken cancellationToken = default);
}
