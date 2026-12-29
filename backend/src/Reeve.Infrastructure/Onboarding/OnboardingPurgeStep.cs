using Microsoft.Extensions.Logging;
using Reeve.Application.Onboarding;
using Reeve.Infrastructure.Maintenance;

namespace Reeve.Infrastructure.Onboarding;

public sealed partial class OnboardingPurgeStep(
    IOnboardingSessionStore store,
    ILogger<OnboardingPurgeStep> logger) : IMaintenanceStep
{
    public async Task<StepOutcome> RunAsync(CancellationToken stop)
    {
        var purged = await store.PurgeTerminalAsync(stop).ConfigureAwait(false);
        if (purged > 0)
        {
            LogPurged(logger, purged);
        }

        return new StepOutcome.Done();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Onboarding sessions: purged {Purged} terminal session(s).")]
    private static partial void LogPurged(ILogger logger, int purged);
}
