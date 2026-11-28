using System.Threading.Channels;
using Reeve.Application.Abstractions;

namespace Reeve.Infrastructure.Plugins;

public interface ITrustedKeysRevalidationSignal
{
    void Request();

    Task WaitAsync(TimeSpan timeout, CancellationToken cancellationToken);

    IDisposable ListenForPeers();
}

public sealed class TrustedKeysRevalidationSignal(TimeProvider timeProvider, IClusterBus bus) : ITrustedKeysRevalidationSignal
{
    private readonly Channel<bool> channel = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });

    public void Request()
    {
        channel.Writer.TryWrite(true);
        _ = PublishAsync();
    }

    public IDisposable ListenForPeers() =>
        bus.Subscribe<ClusterSignal>(ClusterChannels.TrustedKeysRevalidationRequested, (_, _) =>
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
            await channel.Reader.ReadAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task PublishAsync()
    {
        try
        {
            await bus.PublishAsync(ClusterChannels.TrustedKeysRevalidationRequested, new ClusterSignal()).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }
}
