using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Blueprints;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Blueprints;

public sealed partial class BlueprintValidationJob(
    IServiceScopeFactory scopeFactory,
    IOptions<BlueprintsOptions> options,
    TimeProvider time,
    ILogger<BlueprintValidationJob> logger) : IOwnedJob
{
    public const string Key = "blueprint-validation";

    private readonly int validationHour = options.Value.ValidationHourOfDay;

    public async Task RunAsync(OwnedContext context, CancellationToken stop)
    {
        LogBlueprintValidationStarted(logger, validationHour);

        while (!stop.IsCancellationRequested)
        {
            var delay = ComputeDelayUntilNextRun();
            LogNextRun(logger, delay);

            try
            {
                await Task.Delay(delay, time, stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }

            await RunValidationPassAsync(context, stop).ConfigureAwait(false);
        }
    }

    internal async Task RunValidationPassAsync(OwnedContext context, CancellationToken cancellationToken)
    {
        logger.LogInformation("Running scheduled blueprint binding-validation pass.");

        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var service = scope.ServiceProvider.GetRequiredService<IBlueprintRepositoryService>();

            var home = await db.Homes.AsNoTracking().OrderBy(entity => entity.CreatedAtUtc).ThenBy(entity => entity.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            var homeId = home?.Id ?? Guid.Empty;

            context.EnsureOwner();
            await service.ValidateAllInstallationsAsync(Guid.Empty, homeId, cancellationToken).ConfigureAwait(false);
            logger.LogInformation("Blueprint binding-validation pass completed successfully.");
        }
        catch (Exception ex) when (ex is not OwnershipLostException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "Blueprint binding-validation pass failed.");
        }
    }

    private TimeSpan ComputeDelayUntilNextRun()
    {
        var now = time.GetLocalNow().DateTime;
        var next = now.Date.AddHours(validationHour);
        if (next <= now)
            next = next.AddDays(1);
        return next - now;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Blueprint validation job started. Daily validation scheduled at {Hour:D2}:00 local time.")]
    private static partial void LogBlueprintValidationStarted(ILogger logger, int hour);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Next blueprint validation run in {Delay}")]
    private static partial void LogNextRun(ILogger logger, TimeSpan delay);
}
