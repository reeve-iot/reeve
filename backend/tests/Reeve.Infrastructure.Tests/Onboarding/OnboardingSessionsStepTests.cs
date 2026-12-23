using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Onboarding;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.Onboarding;
using Xunit;

namespace Reeve.Infrastructure.Tests.Onboarding;

public sealed class OnboardingSessionsStepTests
{
    [Fact]
    public async Task A_run_fires_every_sweep_once()
    {
        var store = Substitute.For<IOnboardingSessionStore>();

        var outcome = await new OnboardingSessionsStep(store, NullLogger<OnboardingSessionsStep>.Instance).RunAsync(CancellationToken.None);

        outcome.Should().BeOfType<StepOutcome.Done>();
        await store.Received(1).ExpireIdlePendingAsync(Arg.Any<CancellationToken>());
        await store.Received(1).TimeOutStuckCommissioningAsync(Arg.Any<CancellationToken>());
        await store.Received(1).TimeOutUncorrelatedCommissioningAsync(Arg.Any<CancellationToken>());
        await store.Received(1).PurgeTerminalAsync(Arg.Any<CancellationToken>());
    }
}
