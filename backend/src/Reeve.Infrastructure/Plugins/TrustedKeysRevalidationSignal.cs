using Reeve.Application.Abstractions;

namespace Reeve.Infrastructure.Plugins;

public interface ITrustedKeysRevalidationSignal
{
    void Request();

    void KeysChanged();

    IDisposable ListenForKeyChanges(Action onChange);
}

public sealed class TrustedKeysRevalidationSignal(IClusterBus bus) : ITrustedKeysRevalidationSignal
{
    private readonly Lock gate = new();
    private readonly List<Action> keyChangeListeners = [];

    public void Request()
    {
        KeysChanged();
        _ = PublishAsync();
    }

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
