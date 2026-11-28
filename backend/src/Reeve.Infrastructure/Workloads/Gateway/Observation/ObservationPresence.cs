namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

internal sealed class ObservationPresence(IWorkloadSessionRegistry sessions, TimeProvider time)
{
    private readonly SemaphoreSlim _sampling = new(1, 1);
    private Dictionary<Guid, WorkloadSessionInfo> _snapshot = [];
    private DateTimeOffset _sampledAt = DateTimeOffset.MinValue;
    private bool _sampled;

    public async ValueTask<WorkloadSessionInfo?> GetAsync(Guid instanceId, CancellationToken ct)
    {
        if (!Fresh()) await SampleAsync(ct).ConfigureAwait(false);
        return Volatile.Read(ref _snapshot).GetValueOrDefault(instanceId);
    }

    private async Task SampleAsync(CancellationToken ct)
    {
        await _sampling.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Fresh()) return;
            var all = await sessions.GetAllAsync(ct).ConfigureAwait(false);
            var snapshot = new Dictionary<Guid, WorkloadSessionInfo>();
            if (all is not null)
                foreach (var session in all)
                    snapshot[session.InstanceId] = session;
            Volatile.Write(ref _snapshot, snapshot);
            _sampledAt = time.GetUtcNow();
            _sampled = true;
        }
        finally
        {
            _sampling.Release();
        }
    }

    private bool Fresh() => _sampled && time.GetUtcNow() - _sampledAt < ObservationInstanceReader.PresenceSampleInterval;
}
