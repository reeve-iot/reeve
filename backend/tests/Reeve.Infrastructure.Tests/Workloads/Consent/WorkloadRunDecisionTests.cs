using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.Consent;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.Consent;

public sealed class WorkloadRunDecisionTests
{
    [Theory]
    [InlineData(true, false, WorkloadRunVerdict.Run)]
    [InlineData(false, false, WorkloadRunVerdict.HoldDisabled)]
    [InlineData(true, true, WorkloadRunVerdict.HoldConsent)]
    [InlineData(false, true, WorkloadRunVerdict.HoldDisabled)]
    public void A_workload_runs_only_when_enabled_and_consent_holds_nothing_back(
        bool enabled, bool consentHolds, WorkloadRunVerdict expected)
        => WorkloadRunDecision.Decide(enabled, consentHolds).Should().Be(expected);
}
