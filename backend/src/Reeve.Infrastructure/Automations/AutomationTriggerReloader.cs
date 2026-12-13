using System.Collections.Concurrent;
using System.Collections.Immutable;
using Reeve.Application.Automations;

namespace Reeve.Infrastructure.Automations;

public sealed class AutomationTriggerReloader : IAutomationTriggerReloader
{
    private readonly ConcurrentDictionary<string, byte> _typeRestarts = new(StringComparer.OrdinalIgnoreCase);

    private readonly Lock _lock = new();
    private ImmutableList<TriggerSyncRequests> _loops = ImmutableList<TriggerSyncRequests>.Empty;

    public void RequestTypeRestartHere(string triggerTypeId)
    {
        if (!string.IsNullOrWhiteSpace(triggerTypeId))
        {
            _typeRestarts[triggerTypeId] = 0;
        }
        WakeLocalLoops();
    }

    public void RequestSyncHere() => WakeLocalLoops();

    public TriggerSyncRequests SubscribeSyncRequests()
    {
        var requests = new TriggerSyncRequests(this);
        lock (_lock)
        {
            _loops = _loops.Add(requests);
        }
        return requests;
    }

    public int PendingTypeRestartCount => _typeRestarts.Count;

    public IReadOnlyCollection<string> DrainTypeRestarts() => DrainTypeRestarts(_ => true);

    public IReadOnlyCollection<string> DrainTypeRestarts(Func<string, bool> takes)
    {
        var drained = new List<string>(_typeRestarts.Count);
        foreach (var key in _typeRestarts.Keys)
        {
            if (takes(key) && _typeRestarts.TryRemove(key, out _))
            {
                drained.Add(key);
            }
        }
        return drained;
    }

    private void WakeLocalLoops()
    {
        foreach (var loop in _loops)
        {
            loop.Signal();
        }
    }

    private void Unsubscribe(TriggerSyncRequests requests)
    {
        lock (_lock)
        {
            _loops = _loops.Remove(requests);
        }
    }

    public sealed class TriggerSyncRequests : IDisposable
    {
        private readonly AutomationTriggerReloader _owner;
        private readonly SemaphoreSlim _pending = new(0, 1);
        private int _disposed;

        internal TriggerSyncRequests(AutomationTriggerReloader owner) => _owner = owner;

        internal void Signal()
        {
            if (_pending.CurrentCount != 0) return;
            try { _pending.Release(); }
            catch (SemaphoreFullException) { }
        }

        public bool TryTake() => _pending.Wait(0);

        public async Task<bool> WaitAsync(TimeSpan backstop, CancellationToken cancellationToken)
        {
            return await _pending.WaitAsync(backstop, cancellationToken).ConfigureAwait(false);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _owner.Unsubscribe(this);
        }
    }
}
