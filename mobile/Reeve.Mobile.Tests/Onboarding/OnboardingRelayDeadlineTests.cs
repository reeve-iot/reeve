using System.Text.RegularExpressions;
using AwesomeAssertions;
using Reeve.Mobile.Core.Services.Onboarding;

namespace Reeve.Mobile.Tests;

public sealed partial class OnboardingRelayDeadlineTests
{
    [GeneratedRegex(@"ProviderCommissionTimeout\s*\{[^}]*\}\s*=\s*TimeSpan\.From(?<unit>Seconds|Minutes)\s*\(\s*(?<value>\d+(?:\.\d+)?)\s*\)")]
    private static partial Regex ProviderCommissionTimeout { get; }

    private static OnboardingApiClient ClientAsDiBuildsIt(TimeSpan? sharedTimeout = null)
    {
        var shared = new HttpClient();
        if (sharedTimeout is { } timeout)
        {
            shared.Timeout = timeout;
        }

        return new OnboardingApiClient(shared, new FakeSessionManager(), new FakeCookieSessionStore());
    }

    [Fact]
    public void ASharedClientThatIsAlreadyLongEnoughIsReusedRatherThanDuplicated()
    {
        var generous = OnboardingApiClient.CompleteDeadline + TimeSpan.FromMinutes(1);

        ClientAsDiBuildsIt(generous).EffectiveCompleteDeadline.Should().Be(
            generous,
            "a second connection pool is a cost, not a goal. The rule is a FLOOR on the deadline — if the shared "
            + "client already clears it, the relay rides the shared client and nothing is duplicated");

        ClientAsDiBuildsIt(Timeout.InfiniteTimeSpan).EffectiveCompleteDeadline.Should().Be(
            Timeout.InfiniteTimeSpan, "an infinite shared timeout clears the floor too");
    }
}
