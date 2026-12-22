using System.Net;
using Reeve.Infrastructure.RateLimiting;

namespace Reeve.Infrastructure.Plugins.Pools.Egress;

internal enum PendingAdmission
{
    Admitted,
    SourceFull,
    ListenerFull,
}

internal sealed class PendingHandshakes(int listenerLimit, int sourceLimit)
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, int> bySource = new(StringComparer.Ordinal);
    private int total;

    public PendingAdmission TryTake(IPAddress? source)
    {
        var key = ClientAddressKey.From(source);
        lock (gate)
        {
            if (total >= listenerLimit)
            {
                return PendingAdmission.ListenerFull;
            }

            var held = bySource.GetValueOrDefault(key);
            if (held >= sourceLimit)
            {
                return PendingAdmission.SourceFull;
            }

            bySource[key] = held + 1;
            total++;
            return PendingAdmission.Admitted;
        }
    }

    public void Release(IPAddress? source)
    {
        var key = ClientAddressKey.From(source);
        lock (gate)
        {
            if (!bySource.TryGetValue(key, out var held))
            {
                return;
            }

            if (held == 1)
            {
                bySource.Remove(key);
            }
            else
            {
                bySource[key] = held - 1;
            }

            total--;
        }
    }
}
