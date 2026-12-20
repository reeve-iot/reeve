namespace Reeve.PluginHost.Protocol.Session;

public sealed class InboundSlots(int limit)
{
    private readonly Dictionary<string, int> inFlight = [];
    private readonly object sync = new();

    public int Tracked
    {
        get
        {
            lock (sync)
            {
                return inFlight.Count;
            }
        }
    }

    public int InFlight(string? caller)
    {
        lock (sync)
        {
            return inFlight.GetValueOrDefault(KeyOf(caller));
        }
    }

    public InboundAdmission Enter(string? caller)
    {
        var key = KeyOf(caller);
        lock (sync)
        {
            var count = inFlight.GetValueOrDefault(key);
            if (count >= limit)
            {
                return InboundAdmission.Full.Instance;
            }

            inFlight[key] = count + 1;
        }

        return new InboundAdmission.Taken(this, key);
    }

    private static string KeyOf(string? caller) => caller ?? string.Empty;

    private void Leave(string key)
    {
        lock (sync)
        {
            var count = inFlight[key] - 1;
            if (count == 0)
            {
                inFlight.Remove(key);
            }
            else
            {
                inFlight[key] = count;
            }
        }
    }

    public abstract class InboundAdmission
    {
        private InboundAdmission()
        {
        }

        public sealed class Full : InboundAdmission
        {
            public static readonly Full Instance = new();
        }

        public sealed class Taken : InboundAdmission, IDisposable
        {
            private readonly InboundSlots owner;
            private readonly string key;
            private int left;

            internal Taken(InboundSlots owner, string key)
            {
                this.owner = owner;
                this.key = key;
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref left, 1) == 0)
                {
                    owner.Leave(key);
                }
            }
        }
    }
}
