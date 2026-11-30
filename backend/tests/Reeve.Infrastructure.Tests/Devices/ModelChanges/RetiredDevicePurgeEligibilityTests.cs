using AwesomeAssertions;
using Reeve.Infrastructure.Devices.ModelChanges;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.ModelChanges;

public sealed class RetiredDevicePurgeEligibilityTests
{
    private static readonly DateTimeOffset Cutoff = DateTimeOffset.Parse("2026-10-01T12:00:00Z");

    [Fact]
    public void Purge_requires_old_retirement_without_references_or_meter()
    {
        var old = Cutoff.AddTicks(-1);
        RetiredDevicePurgeEligibility.CanPurge(true, old, Cutoff, false, false).Should().BeTrue();
        RetiredDevicePurgeEligibility.CanPurge(true, Cutoff, Cutoff, false, false).Should().BeFalse();
        RetiredDevicePurgeEligibility.CanPurge(false, old, Cutoff, false, false).Should().BeFalse();
        RetiredDevicePurgeEligibility.CanPurge(true, old, Cutoff, true, false).Should().BeFalse();
        RetiredDevicePurgeEligibility.CanPurge(true, old, Cutoff, false, true).Should().BeFalse();
    }
}
