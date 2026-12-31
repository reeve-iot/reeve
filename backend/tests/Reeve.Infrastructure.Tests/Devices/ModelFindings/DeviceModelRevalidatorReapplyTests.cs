using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Automations;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.ModelFindings;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.ModelFindings;

public sealed class DeviceModelRevalidatorReapplyTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 10, 12, 0, 0, TimeSpan.Zero);

    private readonly IDeviceModelFindingStore store = Substitute.For<IDeviceModelFindingStore>();
    private readonly IDeviceModelAlerts alerts = Substitute.For<IDeviceModelAlerts>();

    private DeviceModelRevalidator Revalidator()
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        return new DeviceModelRevalidator(store, [], clock, Substitute.For<IDeviceModelFindingDeltaNotifier>(), NullLogger<DeviceModelRevalidator>.Instance, alerts);
    }

    [Fact]
    public async Task The_automations_it_stops_are_reported()
    {
        var workflowId = Guid.NewGuid();
        HoldChange[] changes = [new HoldChange.Stopped(Guid.NewGuid(), "Porch", Now, [new AutomationHoldFact(AutomationDisabledReasons.DeviceModel, null)])];
        store.ReapplyBlockingAsync(workflowId, Now, Arg.Any<CancellationToken>()).Returns(changes);

        await Revalidator().ReapplyBlockingAsync(workflowId, CancellationToken.None);

        await alerts.Received(1).AutomationHoldsChangedAsync(
            Arg.Is<IReadOnlyCollection<HoldChange>>(list => list.SequenceEqual(changes)), null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_failed_reapply_is_swallowed_and_reports_nothing()
    {
        store.ReapplyBlockingAsync(Arg.Any<Guid>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<HoldChange>>(_ => throw new InvalidOperationException("database down"));

        var act = () => Revalidator().ReapplyBlockingAsync(Guid.NewGuid(), CancellationToken.None);

        await act.Should().NotThrowAsync();
        await alerts.DidNotReceiveWithAnyArgs().AutomationHoldsChangedAsync(default!, default, default);
    }
}
