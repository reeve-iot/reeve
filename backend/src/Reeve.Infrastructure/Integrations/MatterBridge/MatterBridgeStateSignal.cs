using System.Collections.Concurrent;

namespace Reeve.Infrastructure.Integrations.MatterBridge;

public sealed class MatterBridgeStateSignal
{
    private readonly ConcurrentDictionary<Guid, Action> subscribers = new();

    public IDisposable Subscribe(Action onChanged)
    {
        ArgumentNullException.ThrowIfNull(onChanged);
        var key = Guid.NewGuid();
        subscribers[key] = onChanged;
        return new Subscription(subscribers, key);
    }

    internal void Raise()
    {
        List<Exception>? failures = null;
        foreach (var subscriber in subscribers.Values)
        {
            try { subscriber(); }
            catch (Exception exception) { (failures ??= []).Add(exception); }
        }

        if (failures is not null) throw new AggregateException("One or more Matter state subscribers failed.", failures);
    }

    private sealed class Subscription(ConcurrentDictionary<Guid, Action> owner, Guid key) : IDisposable
    {
        public void Dispose() => owner.TryRemove(key, out _);
    }
}
