using Microsoft.Extensions.Logging;
using Reeve.Application.Onboarding;
using Reeve.Infrastructure.Maintenance;

namespace Reeve.Infrastructure.Onboarding;

public sealed partial class OnboardingSessionsStep(
    IOnboardingSessionStore store,
    ILogger<OnboardingSessionsStep> logger) : IMaintenanceStep
{
    public async Task<StepOutcome> RunAsync(CancellationToken stop)
    {
        var expiredPending = await store.ExpireIdlePendingAsync(stop).ConfigureAwait(false);
        var stuckCommissioning = await store.TimeOutStuckCommissioningAsync(stop).ConfigureAwait(false);
        var uncorrelated = await store.TimeOutUncorrelatedCommissioningAsync(stop).ConfigureAwait(false);
        var purged = await store.PurgeTerminalAsync(stop).ConfigureAwait(false);

        if (expiredPending > 0 || stuckCommissioning > 0 || uncorrelated > 0 || purged > 0)
        {
            LogPassTransitioned(logger, expiredPending, stuckCommissioning, uncorrelated, purged);
        }

        return new StepOutcome.Done();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Onboarding sessions: expired {ExpiredPending} idle-pending, timed out {Stuck} stuck-commissioning, failed {Uncorrelated} uncorrelated-commissioning, purged {Purged} terminal session(s).")]
    private static partial void LogPassTransitioned(ILogger logger, int expiredPending, int stuck, int uncorrelated, int purged);
}
