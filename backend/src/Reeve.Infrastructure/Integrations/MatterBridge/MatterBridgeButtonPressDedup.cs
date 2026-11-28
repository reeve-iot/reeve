using Reeve.Workloads.Abstractions;
using Reeve.Infrastructure.Automations.Triggers;

namespace Reeve.Infrastructure.Integrations.MatterBridge;

public sealed class MatterBridgeButtonPressDedup(TimeProvider time)
{
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(10);

    private readonly object sync = new();
    [SingleNodeState("Presses of the last ten seconds seen by this link holder; every copy of a press converges here.")]
    private readonly Dictionary<string, Entry> seen = new(StringComparer.Ordinal);

    internal int TrackedKeys { get { lock (sync) return seen.Count; } }

    public bool Admit(string key, Guid origin)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        var now = time.GetTimestamp();
        var expiry = now + (long)(Window.Ticks * ((double)time.TimestampFrequency / TimeSpan.TicksPerSecond));
        lock (sync)
        {
            Prune(now);
            if (seen.TryGetValue(key, out var held))
            {
                if (!FireDedupKey.IsPayloadNamed(key) || held.Origin != origin) return false;
                seen[key] = held with { Expiry = expiry };
                return true;
            }
            seen[key] = new Entry(origin, expiry);
            return true;
        }
    }

    private void Prune(long now)
    {
        List<string>? expired = null;
        foreach (var (key, entry) in seen)
            if (entry.Expiry <= now) (expired ??= []).Add(key);
        if (expired is null) return;
        foreach (var key in expired) seen.Remove(key);
    }

    private readonly record struct Entry(Guid Origin, long Expiry);
}
