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
        var failures = new List<Exception>();
        foreach (var meter in plan.Pending)
        {
            try
            {
                await fill.FillAsync(meter, plan.Held[meter.MeterId], now, stop).ConfigureAwait(false);
            }
            catch (Exception failure) when (!stop.IsCancellationRequested)
            {
                failures.Add(new InvalidOperationException($"Meter {meter.MeterId}: {failure.Message}", failure));
            }
        }

        if (failures.Count > 0)
        {
            throw new AggregateException($"The history of {failures.Count} meter(s) could not be filled.", failures);
        }

        return new StepOutcome.Done(NextIn: ClosingTime.UntilNextRun(time.GetUtcNow()));
    }
}
