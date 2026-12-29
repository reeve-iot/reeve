using Microsoft.Extensions.Logging;
using Reeve.Application.Generations;
using Reeve.Application.Onboarding;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.Plugins.Operations;

namespace Reeve.Infrastructure.Onboarding;

public sealed partial class OnboardingSessionsStep(
    IOnboardingSessionStore store,
    IConfigView<UpkeepState> upkeep,
    ILogger<OnboardingSessionsStep> logger) : IMaintenanceStep
{
    public async Task<StepOutcome> RunAsync(CancellationToken stop)
    {
        if (upkeep.TryGet() is not { OnboardingOpen: true })
        {
            return new StepOutcome.Done();
        }

        var expiredPending = await store.ExpireIdlePendingAsync(stop).ConfigureAwait(false);
        var stuckCommissioning = await store.TimeOutStuckCommissioningAsync(stop).ConfigureAwait(false);
        var uncorrelated = await store.TimeOutUncorrelatedCommissioningAsync(stop).ConfigureAwait(false);

        if (expiredPending > 0 || stuckCommissioning > 0 || uncorrelated > 0)
        {
            LogPassTransitioned(logger, expiredPending, stuckCommissioning, uncorrelated);
        }

        return new StepOutcome.Done();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Onboarding sessions: expired {ExpiredPending} idle-pending, timed out {Stuck} stuck-commissioning, failed {Uncorrelated} uncorrelated-commissioning session(s).")]
    private static partial void LogPassTransitioned(ILogger logger, int expiredPending, int stuck, int uncorrelated);
}
