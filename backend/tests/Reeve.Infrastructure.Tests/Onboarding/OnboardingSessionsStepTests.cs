using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Onboarding;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.Onboarding;
using Reeve.Infrastructure.Plugins.Operations;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Onboarding;

public sealed class OnboardingSessionsStepTests
{
    private readonly IOnboardingSessionStore store = Substitute.For<IOnboardingSessionStore>();
    private readonly SettableConfigView<UpkeepState> upkeep = new();

    [Fact]
    public async Task Sessions_are_swept_only_while_one_is_open()
    {
        await RunAsync();
        upkeep.Set(UpkeepStates.Of());
        await RunAsync();
        store.ReceivedCalls().Should().BeEmpty();

        upkeep.Set(UpkeepStates.Of(onboardingOpen: true));
        await RunAsync();

        await store.Received(1).ExpireIdlePendingAsync(Arg.Any<CancellationToken>());
        await store.Received(1).TimeOutStuckCommissioningAsync(Arg.Any<CancellationToken>());
        await store.Received(1).TimeOutUncorrelatedCommissioningAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Ended_sessions_are_purged_by_their_own_step()
    {
        var outcome = await new OnboardingPurgeStep(store, NullLogger<OnboardingPurgeStep>.Instance).RunAsync(CancellationToken.None);

        outcome.Should().BeOfType<StepOutcome.Done>();
        await store.Received(1).PurgeTerminalAsync(Arg.Any<CancellationToken>());
    }

    private async Task RunAsync() =>
        (await new OnboardingSessionsStep(store, upkeep, NullLogger<OnboardingSessionsStep>.Instance).RunAsync(CancellationToken.None))
            .Should().BeOfType<StepOutcome.Done>();
}
