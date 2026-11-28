using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Onboarding;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Units;

namespace Reeve.Infrastructure.Onboarding;

public sealed class OnboardingSessionMaintenanceJob(
    IServiceScopeFactory scopeFactory,
    IOptions<OnboardingSessionOptions> options,
    TimeProvider time,
    ILogger<OnboardingSessionMaintenanceJob> logger) : IOwnedJob
{
    public const string Key = "onboarding-session-maintenance";

    private readonly OnboardingSessionOptions opts = options.Value;

    public async Task RunAsync(OwnedContext context, CancellationToken stop)
    {
        var interval = TimeSpan.FromSeconds(opts.SweepIntervalSeconds > 0 ? opts.SweepIntervalSeconds : 60);
        logger.LogInformation(
            "Onboarding-session maintenance job started. Sweep interval: {Interval}s.",
            interval.TotalSeconds);

        while (!stop.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, time, stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }

            try
            {
                await RunSweepsOnceAsync(stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Onboarding-session maintenance sweep failed; will retry on the next interval.");
            }
        }
    }

    internal async Task RunSweepsOnceAsync(CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IOnboardingSessionStore>();

        var expiredPending = await store.ExpireIdlePendingAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var stuckCommissioning = await store.TimeOutStuckCommissioningAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var uncorrelated = await store.TimeOutUncorrelatedCommissioningAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var purged = await store.PurgeTerminalAsync(cancellationToken);

        if (expiredPending > 0 || stuckCommissioning > 0 || uncorrelated > 0 || purged > 0)
        {
            logger.LogInformation(
                "Onboarding-session maintenance pass: expired {ExpiredPending} idle-pending, timed out {Stuck} stuck-commissioning, "
                + "failed {Uncorrelated} uncorrelated-commissioning, purged {Purged} terminal session(s).",
                expiredPending, stuckCommissioning, uncorrelated, purged);
        }
        else
        {
            logger.LogDebug("Onboarding-session maintenance pass completed; no sessions transitioned or purged.");
        }
    }
}
