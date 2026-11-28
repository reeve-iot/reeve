using System.Threading.Channels;
using Reeve.Application.Abstractions;

namespace Reeve.Infrastructure.Devices;

public interface IDeviceHistorySweepSignal
{
    void Request();

    Task WaitAsync(TimeSpan timeout, CancellationToken cancellationToken);

    IDisposable ListenForPeers();
}

public sealed class DeviceHistorySweepSignal(TimeProvider timeProvider, IClusterBus bus) : IDeviceHistorySweepSignal
{
    private readonly Channel<bool> channel = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });

    public void Request()
    {
        channel.Writer.TryWrite(true);
        _ = bus.PublishAsync(ClusterChannels.DeviceHistorySweepRequested, new ClusterSignal());
    }

    public IDisposable ListenForPeers() =>
        bus.Subscribe<ClusterSignal>(ClusterChannels.DeviceHistorySweepRequested, (_, _) =>
        {
            channel.Writer.TryWrite(true);
            return Task.CompletedTask;
        });

    public async Task WaitAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var expiry = new CancellationTokenSource(timeout, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, expiry.Token);
        try
        {
            await channel.Reader.ReadAsync(linked.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }
    }
}
