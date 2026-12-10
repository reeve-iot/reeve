using Reeve.Application.Abstractions;

namespace Reeve.Infrastructure.Integrations.MatterBridge.Link;

internal sealed class MatterBridgeLinkSequence
{
    private readonly ISystemClock systemClock;
    private long linkSequence;

    internal MatterBridgeLinkSequence(ISystemClock systemClock)
    {
        this.systemClock = systemClock;
        linkSequence = (systemClock.UtcNow - DateTimeOffset.UnixEpoch).Ticks / TimeSpan.TicksPerMicrosecond;
    }

    internal long Next()
    {
        var now = (systemClock.UtcNow - DateTimeOffset.UnixEpoch).Ticks / TimeSpan.TicksPerMicrosecond;
        var observed = Interlocked.Read(ref linkSequence);
        while (true)
        {
            var next = Math.Max(observed + 1, now);
            var prior = Interlocked.CompareExchange(ref linkSequence, next, observed);
            if (prior == observed) return next;
            observed = prior;
        }
    }
}
