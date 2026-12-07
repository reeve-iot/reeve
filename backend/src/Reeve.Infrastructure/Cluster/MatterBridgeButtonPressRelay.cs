using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Integrations.MatterBridge;

namespace Reeve.Infrastructure.Cluster;

public sealed partial class MatterBridgeButtonPressRelay(IClusterBus bus, ILogger<MatterBridgeButtonPressRelay> logger) : IMatterBridgeButtonPressRelay
{
    public async ValueTask<bool> TryPublishAsync(MatterBridgeButtonPress press, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(press);
        try { return await bus.PublishCountedAsync(ClusterChannels.MatterBridgeButtonPress, press, ct).ConfigureAwait(false) > 0; }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogButtonPressRelayFailed(logger, ex, press.LogicalDeviceId);
            return false;
        }
    }

    public IDisposable Subscribe(Func<MatterBridgeButtonPress, CancellationToken, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return bus.Subscribe<MatterBridgeButtonPress>(ClusterChannels.MatterBridgeButtonPress, async (press, ct) =>
        {
            try { await handler(press, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "The Matter bridge button press subscriber failed for device {DeviceId}.", press.LogicalDeviceId);
            }
        });
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "A Matter bridge button press for device {DeviceId} could not be relayed.")]
    private static partial void LogButtonPressRelayFailed(ILogger logger, Exception exception, Guid deviceId);
}
