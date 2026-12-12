using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Telemetry;

namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

internal sealed class ObservationDispatchGate
{
    private readonly Dictionary<Guid, Entry> _entries = [];
    private readonly TimeSpan _waitLimit;
    private readonly TimeProvider _time;
    private readonly ObservationMetrics _metrics;
    private readonly ILogger _logger;
    private long _timeouts;
    private int _waiting;

    public ObservationDispatchGate(IOptions<WorkloadObservationReplicationOptions> options, TimeProvider time,
        ObservationMetrics metrics, ILogger<ObservationDispatchGate> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        _waitLimit = options.Value.HandoverDrainTimeout;
        _time = time;
        _metrics = metrics;
        _logger = logger;
    }

    public int TrackedInstances
    {
        get { lock (_entries) return _entries.Count; }
    }

    internal long GateTimeouts => Interlocked.Read(ref _timeouts);

    internal int Waiting => Volatile.Read(ref _waiting);

    public async ValueTask<IDisposable> EnterAsync(Guid instanceId, string workloadId, CancellationToken ct)
    {
        var enteredAt = _time.GetTimestamp();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            Entry entry;
            lock (_entries)
            {
                if (!_entries.TryGetValue(instanceId, out entry!))
                    _entries[instanceId] = entry = new Entry();
                entry.Users++;
            }

            if (entry.Gate.Wait(0))
            {
                if (Held(instanceId, entry)) return Taken(instanceId, entry, workloadId, enteredAt);
                continue;
            }

            if (await WaitForGateAsync(instanceId, entry, workloadId, enteredAt, ct).ConfigureAwait(false) is { } lease) return lease;
        }
    }

    private async ValueTask<Lease?> WaitForGateAsync(Guid instanceId, Entry entry, string workloadId, long enteredAt, CancellationToken ct)
    {
        CancellationToken abandoned;
        lock (_entries) abandoned = (entry.Abandon ??= new CancellationTokenSource()).Token;
        try
        {
            using var limit = new CancellationTokenSource(_waitLimit, _time);
            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token, abandoned);
            Interlocked.Increment(ref _waiting);
            try
            {
                await entry.Gate.WaitAsync(waiting.Token).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref _waiting);
            }

            if (Held(instanceId, entry)) return Taken(instanceId, entry, workloadId, enteredAt);
            return null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Leave(instanceId, entry);
            if (!abandoned.IsCancellationRequested) Abandon(instanceId, entry);
            return null;
        }
        catch
        {
            Leave(instanceId, entry);
            ct.ThrowIfCancellationRequested();
            throw;
        }
    }

    private Lease Taken(Guid instanceId, Entry entry, string workloadId, long enteredAt)
    {
        _metrics.GateWait(workloadId, _time.GetElapsedTime(enteredAt));
        return new Lease(this, instanceId, entry);
    }

    private bool Held(Guid instanceId, Entry entry)
    {
        lock (_entries)
        {
            if (!entry.Abandoned) return true;
        }

        entry.Gate.Release();
        Leave(instanceId, entry);
        return false;
    }

    private void Abandon(Guid instanceId, Entry entry)
    {
        CancellationTokenSource abandon;
        lock (_entries)
        {
            if (entry.Abandoned) return;
            entry.Abandoned = true;
            if (_entries.TryGetValue(instanceId, out var current) && current == entry) _entries.Remove(instanceId);
            abandon = entry.Abandon ??= new CancellationTokenSource();
        }

        Interlocked.Increment(ref _timeouts);
        _metrics.GateTimeout();
        _logger.LogWarning("A plugin call for workload instance {InstanceId} held the observation dispatch gate for longer than " +
                           "{WaitLimit}; later dispatch no longer waits for it", instanceId, _waitLimit);
        abandon.Cancel();
    }

    private void Leave(Guid instanceId, Entry entry)
    {
        lock (_entries)
        {
            if (--entry.Users == 0 && _entries.TryGetValue(instanceId, out var current) && current == entry)
                _entries.Remove(instanceId);
        }
    }

    private sealed class Entry
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int Users;
        public CancellationTokenSource? Abandon;
        public bool Abandoned;
    }

    private sealed class Lease : IDisposable
    {
        private readonly ObservationDispatchGate _owner;
        private readonly Guid _instanceId;
        private readonly Entry _entry;
        private int _disposed;

        public Lease(ObservationDispatchGate owner, Guid instanceId, Entry entry)
        {
            _owner = owner;
            _instanceId = instanceId;
            _entry = entry;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _entry.Gate.Release();
            _owner.Leave(_instanceId, _entry);
        }
    }
}
