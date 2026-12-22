using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Automations.Clock;

internal sealed record ClockTrigger(
    Guid Id,
    Guid AutomationId,
    string AutomationName,
    string TriggerTypeId,
    string ConfigurationJson,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset AutomationUpdatedAtUtc,
    DateTimeOffset? Mark);

internal interface IClockTriggerReader
{
    Task<IReadOnlyList<ClockTrigger>> ReadEnabledAsync(CancellationToken cancellationToken);
}

internal sealed class ClockTriggerReader(IServiceScopeFactory scopes) : IClockTriggerReader
{
    public async Task<IReadOnlyList<ClockTrigger>> ReadEnabledAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.AutomationTriggers.AsNoTracking()
            .Where(trigger => trigger.IsEnabled && trigger.Automation.IsEnabled)
            .Select(trigger => new ClockTrigger(
                trigger.Id,
                trigger.AutomationId,
                trigger.Automation.Name,
                trigger.TriggerTypeId,
                trigger.ConfigurationJson,
                trigger.CreatedAtUtc,
                trigger.Automation.UpdatedAtUtc,
                db.TriggerMarks
                    .Where(mark => mark.TriggerId == trigger.Id && mark.Subject == string.Empty)
                    .Select(mark => (DateTimeOffset?)mark.AtUtc)
                    .FirstOrDefault()))
            .ToListAsync(cancellationToken);
    }
}
