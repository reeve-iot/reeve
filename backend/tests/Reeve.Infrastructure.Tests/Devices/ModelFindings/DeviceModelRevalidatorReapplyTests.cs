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
    public async Task The_automations_it_switches_off_are_reported()
    {
        var workflowId = Guid.NewGuid();
        DisabledAutomation[] disabled = [new(Guid.NewGuid(), "Porch")];
        store.ReapplyBlockingAsync(workflowId, Now, Arg.Any<CancellationToken>()).Returns(disabled);

        await Revalidator().ReapplyBlockingAsync(workflowId, CancellationToken.None);

        await alerts.Received(1).AutomationsDisabledAsync(
            Arg.Is<IEnumerable<DisabledAutomation>>(list => list.SequenceEqual(disabled)), AutomationDisabledReasons.DeviceModel, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_failed_reapply_is_swallowed_and_reports_nothing()
    {
        store.ReapplyBlockingAsync(Arg.Any<Guid>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<DisabledAutomation>>(_ => throw new InvalidOperationException("database down"));

        var act = () => Revalidator().ReapplyBlockingAsync(Guid.NewGuid(), CancellationToken.None);

        await act.Should().NotThrowAsync();
        await alerts.DidNotReceiveWithAnyArgs().AutomationsDisabledAsync(default!, default!, default, default);
    }
}
