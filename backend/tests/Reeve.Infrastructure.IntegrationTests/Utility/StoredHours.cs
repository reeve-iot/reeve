using Microsoft.Extensions.Options;
using Reeve.Application.Utility;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Utility.Hours;

namespace Reeve.Infrastructure.IntegrationTests.Utility;

internal static class StoredHours
{
    public static MeterUseReader Reader(ReeveDbContext db, TimeProvider time) =>
        new(db, time, Options.Create(new AutomationFreshnessOptions()));

    public static async Task FillAsync(ReeveDbContext db, TimeProvider time)
    {
        await db.SaveChangesAsync();
        await new MeterHoursStep(db, time, Options.Create(new AutomationFreshnessOptions())).RunAsync(CancellationToken.None);
    }

    public static async Task<UsageResult> UseAsync(
        ReeveDbContext db, TimeProvider time, UtilityMeter meter, DateTimeOffset from, DateTimeOffset to) =>
        (await Reader(db, time).ReadAsync([meter], from, to, CancellationToken.None))[meter.Id].In(from, to);
}
