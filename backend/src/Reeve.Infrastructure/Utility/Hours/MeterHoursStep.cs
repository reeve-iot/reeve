using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Utility.Hours;

internal sealed class MeterHoursStep(
    ReeveDbContext db,
    TimeProvider time,
    IOptions<AutomationFreshnessOptions> freshness) : IMaintenanceStep
{
    public const string Name = "meter-hours";

    public async Task<StepOutcome> RunAsync(CancellationToken stop)
    {
        var now = time.GetUtcNow();
        var pass = new ClosingPass(db, new HeldUntilReader(db, freshness.Value));
        var plan = await pass.PlanAsync(now, stop).ConfigureAwait(false);
        await pass.WriteAsync(plan.Moves, stop).ConfigureAwait(false);

        var fill = new FirstFill(db);
        var failures = plan.Ahead.Select(book => ClosedAhead(book, now)).ToList();
        foreach (var meter in plan.Pending)
        {
            try
            {
                await fill.FillAsync(meter, plan.Held[meter.MeterId], now, stop).ConfigureAwait(false);
            }
            catch (Exception failure) when (!stop.IsCancellationRequested)
            {
                failures.Add(new InvalidOperationException(
                    $"The history of meter {meter.MeterId} could not be filled: {failure.Message}", failure));
            }
        }

        if (failures.Count > 0)
        {
            throw new AggregateException($"{failures.Count} meter(s) could not be counted.", failures);
        }

        return new StepOutcome.Done(NextIn: ClosingTime.UntilNextRun(time.GetUtcNow()));
    }

    internal static Exception ClosedAhead(MeterBook.Current book, DateTimeOffset now) =>
        new InvalidOperationException(
            $"Meter {book.Source.MeterId} is closed until {book.ClosedUntilUtc:u}, but this host's clock says {now:u}, "
            + "so nothing is counted for it until then. Check the host's clock. To count the meter again now, "
            + "save it with another unit, wait a minute and set the unit back. "
            + "This rebuilds its history from telemetry, so hours older than the raw readings become estimates.");
}
