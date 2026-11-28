using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Devices;

internal static class SourceHealthPresentation
{
    public static SourceHealth Compute(
        SourceHealth storedHealth,
        DateTimeOffset lastHeardAtUtc,
        DateTimeOffset now,
        TimeSpan staleTtl)
    {
        if (storedHealth != SourceHealth.Online)
        {
            return storedHealth;
        }

        if (staleTtl <= TimeSpan.Zero)
        {
            return storedHealth;
        }

        var age = now - lastHeardAtUtc;
        return age > staleTtl ? SourceHealth.Degraded : SourceHealth.Online;
    }
}
