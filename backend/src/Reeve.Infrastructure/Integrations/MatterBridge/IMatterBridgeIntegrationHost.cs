using Microsoft.Extensions.Hosting;
using Reeve.MatterBridge.Protocol;

namespace Reeve.Infrastructure.Integrations.MatterBridge;

public interface IMatterBridgeIntegrationHost : IHostedService
{
    Task ReloadAsync(CancellationToken ct);

    Task ResyncExposureAsync(CancellationToken ct);

    bool LinkRunning { get; }

    MatterBridgeCommissioningState? LastCommissioningState { get; }

    MatterBridgeFabricList? LastFabricList { get; }

    Task RemoveFabricAsync(int fabricIndex, CancellationToken ct);

    Task<MatterBridgeCommissioningState?> OpenCommissioningWindowAsync(CancellationToken ct);

    Task<MatterBridgeCommissioningState?> RotatePairingCodeAsync(CancellationToken ct);
}
