using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Alerts;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.MissingReferences;
using Reeve.Infrastructure.Tests.Plugins.Repairs;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.MissingReferences;

public sealed class DeviceKeptForMetersAlertsTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 18, 10, 0, 0, TimeSpan.Zero);

    private readonly InMemoryAlertStore store = new();
    private readonly IDeviceKeptForMetersFacts facts = Substitute.For<IDeviceKeptForMetersFacts>();

    private DeviceKeptForMetersAlerts Create(IAlertRegistry? registry = null) =>
        new(
            facts, registry ?? store, new ComputedConfigView<OpenAlertState>(() => AlertStates.Open(store.ListOpenAsync(
                [DeviceKeptForMetersAlerts.Code]).Result)),
            new TestClock(Now), NullLogger<DeviceKeptForMetersAlerts>.Instance);

    [Fact]
    public async Task A_kept_device_raises_one_open_warning_on_the_device_naming_its_meters()
    {
        var deviceId = Guid.NewGuid();

        await Create().KeptAsync(deviceId, "Mains", ["Heat pump", "Main meter"], CancellationToken.None);

        var row = store.Rows.Should().ContainSingle().Subject;
        row.Kind.Should().Be(DeviceKeptForMetersAlerts.Code);
        row.State.Should().Be(AlertState.Open);
        row.Severity.Should().Be(IssueSeverity.Warning);
        row.Parameters["deviceId"].Should().Be(deviceId.ToString("D"));
        row.Payload.Message.Should().Contain("'Mains'").And.Contain("'Heat pump'").And.Contain("'Main meter'");
    }

    [Fact]
    public async Task A_device_named_like_a_placeholder_keeps_its_name_in_the_alert()
    {
        await Create().KeptAsync(Guid.NewGuid(), "{meters} board", ["Main meter"], CancellationToken.None);

        store.Rows.Should().ContainSingle().Which.Payload.Message.Should().StartWith("'{meters} board'");
    }

    [Fact]
    public async Task A_failing_alert_write_is_not_thrown_to_the_reporting_plugin()
    {
        var registry = Substitute.For<IAlertRegistry>();
        registry.RaiseAsync(Arg.Any<AlertRaiseRequest>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("alerts down"));

        var act = () => Create(registry).KeptAsync(Guid.NewGuid(), "Mains", ["Main meter"], CancellationToken.None);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Reconciliation_clears_the_alerts_of_devices_no_longer_kept_and_keeps_the_rest()
    {
        var stillKept = Guid.NewGuid();
        var deletedOrBack = Guid.NewGuid();
        var alerts = Create();
        await alerts.KeptAsync(stillKept, "Mains", ["Main meter"], CancellationToken.None);
        await alerts.KeptAsync(deletedOrBack, "Garage", ["Garage meter"], CancellationToken.None);
        facts.ReadStillKeptAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(new HashSet<Guid> { stillKept });

        var cleared = await alerts.ReconcileAsync(CancellationToken.None);

        cleared.Should().Be(1);
        store.Rows.Single(row => row.Parameters["deviceId"] == stillKept.ToString("D")).State.Should().Be(AlertState.Open);
        store.Rows.Single(row => row.Parameters["deviceId"] == deletedOrBack.ToString("D")).State.Should().Be(AlertState.Resolved);
        await facts.Received(1).ReadStillKeptAsync(
            Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Count == 2 && ids.Contains(stillKept) && ids.Contains(deletedOrBack)), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Reconciliation_without_open_alerts_reads_no_device_state()
    {
        var cleared = await Create().ReconcileAsync(CancellationToken.None);

        cleared.Should().Be(0);
        await facts.DidNotReceiveWithAnyArgs().ReadStillKeptAsync(default!, default);
    }
}
