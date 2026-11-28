using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices.MissingReferences;

internal static class AutomationDeviceRewire
{
    public static async Task<IReadOnlyList<Guid>> ApplyAsync(ReeveDbContext db, Guid fromDeviceId, Guid toDeviceId, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var lower = JsonSerializer.Serialize(new { deviceId = fromDeviceId.ToString("D") });
        var upper = JsonSerializer.Serialize(new { deviceId = fromDeviceId.ToString("D").ToUpperInvariant() });
        var pattern = $"%{fromDeviceId:D}%";
        var triggerOwners = await db.AutomationTriggers.AsNoTracking()
            .Where(trigger => EF.Functions.JsonContains(trigger.ConfigurationJson, lower) || EF.Functions.JsonContains(trigger.ConfigurationJson, upper))
            .Select(trigger => trigger.AutomationId).ToListAsync(cancellationToken).ConfigureAwait(false);
        var inputOwners = await db.Automations.AsNoTracking()
            .Where(automation => automation.InputParametersJson != null && EF.Functions.ILike(automation.InputParametersJson, pattern))
            .Select(automation => automation.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var owners = triggerOwners.Concat(inputOwners).Distinct().ToArray();
        if (owners.Length == 0) return [];
        await AutomationModelBlock.LockAsync(db, owners, cancellationToken).ConfigureAwait(false);

        var triggers = await db.AutomationTriggers
            .Where(trigger => EF.Functions.JsonContains(trigger.ConfigurationJson, lower) || EF.Functions.JsonContains(trigger.ConfigurationJson, upper))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var trigger in triggers)
            trigger.Update(trigger.TriggerTypeId, Rewrite(trigger.ConfigurationJson, fromDeviceId, toDeviceId)!);

        var automations = await db.Automations.Where(automation => automation.InputParametersJson != null
                && EF.Functions.ILike(automation.InputParametersJson, pattern))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var automation in automations)
            automation.RewriteInputsForHost(Rewrite(automation.InputParametersJson, fromDeviceId, toDeviceId), now);

        return triggers.Select(trigger => trigger.AutomationId).Concat(automations.Select(automation => automation.Id)).Distinct().ToArray();
    }

    public static string? Rewrite(string? json, Guid fromDeviceId, Guid toDeviceId) =>
        json is null
            ? null
            : Regex.Replace(json, Regex.Escape(fromDeviceId.ToString("D")), toDeviceId.ToString("D"),
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}
