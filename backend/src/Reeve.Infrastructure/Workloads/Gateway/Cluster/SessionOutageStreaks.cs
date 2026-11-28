namespace Reeve.Infrastructure.Workloads.Gateway.Cluster;

public readonly record struct SessionOutageDecision(bool Record, DateTimeOffset Since);

public sealed class SessionOutageStreaks(TimeSpan grace)
{
    private readonly Dictionary<Guid, DateTimeOffset> _since = [];

    public SessionOutageDecision Observe(Guid instanceId, AdapterSessionReading reading, DateTimeOffset now)
    {
        if (reading != AdapterSessionReading.Absent)
        {
            _since.Remove(instanceId);
            return default;
        }

        if (!_since.TryGetValue(instanceId, out var since))
        {
            _since[instanceId] = since = now;
        }

        return new SessionOutageDecision(now - since >= grace, since);
    }

    public void Reset() => _since.Clear();

    public void Break(Guid instanceId) => _since.Remove(instanceId);

    public void Retain(IReadOnlyCollection<Guid> listed)
    {
        foreach (var instanceId in _since.Keys.Where(id => !listed.Contains(id)).ToList())
        {
            _since.Remove(instanceId);
        }
    }
}
