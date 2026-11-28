using Reeve.Domain.Entities;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;
using IAuditWriter = Reeve.Application.Auditing.IAuditWriter;
using ISystemClock = Reeve.Application.Abstractions.ISystemClock;

namespace Reeve.Infrastructure.Plugins;

internal static class AutoUpdateDecline
{
    public static bool Applies(PluginAutoUpdateSubscription sub, string version, string baseline)
        => AutoUpdateMatcher.Permits(sub.Mode, baseline, version);

    public static async Task<bool> RecordAsync(
        IAuditWriter audit, ISystemClock clock,
        PluginAutoUpdateSubscription sub, string version, string baseline, CancellationToken cancellationToken)
    {
        if (!Applies(sub, version, baseline))
        {
            return false;
        }

        await audit.WriteAsync(new AuditEntry(null, "plugin.autoupdate.abandoned", "PluginAutoUpdateSubscription", sub.Id,
            new { sub.PluginTypeId, abandonedVersion = version }),
            cancellationToken);
        sub.AdvanceBaselineWithoutInstall(version, clock.UtcNow);
        return true;
    }
}
