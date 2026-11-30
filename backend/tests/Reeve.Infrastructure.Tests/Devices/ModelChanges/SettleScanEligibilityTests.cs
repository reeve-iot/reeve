using AwesomeAssertions;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Infrastructure.Devices.ModelChanges;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.ModelChanges;

public sealed class SettleScanEligibilityTests
{
    [Theory]
    [InlineData(ModelChangeOrigin.Discovery, true)]
    [InlineData(ModelChangeOrigin.Rediscover, true)]
    [InlineData(ModelChangeOrigin.CapabilitiesChanged, false)]
    [InlineData(ModelChangeOrigin.Startup, false)]
    [InlineData(ModelChangeOrigin.Failover, false)]
    [InlineData(ModelChangeOrigin.MigrationOrObjectEdit, false)]
    public void Only_an_unchanged_discovery_or_redescribe_report_triggers_a_settle_scan(ModelChangeOrigin origin, bool expected) =>
        SettleScanEligibility.IsTriggeringReport(ModelChangePathKind.Unchanged, origin).Should().Be(expected);

    [Theory]
    [InlineData(ModelChangePathKind.PersistOnly)]
    [InlineData(ModelChangePathKind.Passthrough)]
    [InlineData(ModelChangePathKind.Structural)]
    public void A_changed_report_triggers_no_settle_scan_of_its_own(ModelChangePathKind path)
    {
        SettleScanEligibility.IsTriggeringReport(path, ModelChangeOrigin.Discovery).Should().BeFalse();
        SettleScanEligibility.IsTriggeringReport(path, ModelChangeOrigin.Rediscover).Should().BeFalse();
    }
}
