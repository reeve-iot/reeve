using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Devices.ModelFindings;

internal static class StoredAutomations
{
    public static Task<Automation> StoredAutomationAsync(this ReeveDbContext db, Guid automationId) =>
        db.Automations.AsNoTracking().Include(automation => automation.Holds).SingleAsync(automation => automation.Id == automationId);

    public static IReadOnlyList<string> HeldFor(this Automation automation) =>
        automation.Holds.Select(hold => hold.Reason).Order().ToArray();
}
