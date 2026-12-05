using System.Threading.Channels;
using Reeve.Application.Abstractions;

namespace Reeve.Infrastructure.Plugins;

public interface ITrustedKeysRevalidationSignal
{
    void Request();

    Task WaitAsync(TimeSpan timeout, CancellationToken cancellationToken);

    IDisposable ListenForPeers();

    void KeysChanged();

    IDisposable ListenForKeyChanges(Action onChange);
}

public sealed class TrustedKeysRevalidationSignal(TimeProvider timeProvider, IClusterBus bus) : ITrustedKeysRevalidationSignal
{
    private readonly Channel<bool> channel = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });

    private readonly Lock gate = new();
    private readonly List<Action> keyChangeListeners = [];

    public void Request()
    {
        KeysChanged();
        channel.Writer.TryWrite(true);
        _ = PublishAsync();
    }

    public IDisposable ListenForPeers() =>
        bus.Subscribe<ClusterSignal>(ClusterChannels.TrustedKeysRevalidationRequested, (_, _) =>
        {
            channel.Writer.TryWrite(true);
            return Task.CompletedTask;
        });

    public void KeysChanged()
    {
        Action[] listeners;
        lock (gate)
            listeners = [.. keyChangeListeners];
        foreach (var listener in listeners)
            listener();
    }

    public IDisposable ListenForKeyChanges(Action onChange)
    {
        lock (gate)
            keyChangeListeners.Add(onChange);
        var peers = bus.Subscribe<ClusterSignal>(ClusterChannels.TrustedKeysRevalidationRequested, (_, _) =>
        {
            onChange();
            return Task.CompletedTask;
        });
        return new KeyChangeSubscription(this, onChange, peers);
    }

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

    private sealed class KeyChangeSubscription(TrustedKeysRevalidationSignal owner, Action onChange, IDisposable peers) : IDisposable
    {
        public void Dispose()
        {
            lock (owner.gate)
                owner.keyChangeListeners.Remove(onChange);
            peers.Dispose();
        }
    }
}
