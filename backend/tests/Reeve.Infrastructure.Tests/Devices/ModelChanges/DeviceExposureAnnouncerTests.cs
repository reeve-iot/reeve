using NSubstitute;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Infrastructure.Devices.ModelChanges;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.ModelChanges;

public sealed class DeviceExposureAnnouncerTests
{
    private static readonly Guid DeviceId = Guid.NewGuid();
    private static readonly ExposureAnnotation Removed = new([new("switch.channels", 2, null, ExposureChange.Removed)], true);
    private static readonly ExposureAnnotation Added = new([new("switch.channels", 3, null, ExposureChange.Added)], false);

    private readonly IDeviceModelAlerts alerts = Substitute.For<IDeviceModelAlerts>();

    private DeviceExposureAnnouncer Announcer() => new(alerts);

    [Fact]
    public async Task A_removed_endpoint_raises_the_event()
    {
        var announcement = new DeviceExposureAnnouncement(DeviceId, "Hall", Removed, false);

        await Announcer().AnnounceAsync(announcement, CancellationToken.None);

        await alerts.Received(1).DeviceExposureChangedAsync(announcement, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_change_that_breaks_no_endpoint_raises_nothing(bool bridgeOnly)
    {
        var announcement = bridgeOnly ? DeviceExposureAnnouncement.BridgeOnly(DeviceId) : new(DeviceId, "Hall", Added, false);

        await Announcer().AnnounceAsync(announcement, CancellationToken.None);

        await alerts.DidNotReceiveWithAnyArgs().DeviceExposureChangedAsync(default!, default);
    }
}
