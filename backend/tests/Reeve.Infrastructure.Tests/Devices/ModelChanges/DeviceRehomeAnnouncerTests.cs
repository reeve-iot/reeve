using NSubstitute;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Infrastructure.Devices.ModelChanges;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.ModelChanges;

public sealed class DeviceRehomeAnnouncerTests
{
    private static readonly DeviceRehomeAnnouncement Announcement = new(Guid.NewGuid(), "Lamp", Guid.NewGuid(), "Lamp 2", true);

    private readonly IDeviceModelAlerts alerts = Substitute.For<IDeviceModelAlerts>();

    private DeviceRehomeAnnouncer Announcer() => new(alerts);

    [Fact]
    public async Task The_event_is_raised_for_the_device_the_source_left()
    {
        await Announcer().AnnounceAsync(Announcement, CancellationToken.None);

        await alerts.Received(1).DeviceRehomedAsync(Announcement, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_bridged_target_whose_endpoints_were_re_identified_gets_the_exposure_event()
    {
        var annotation = new ExposureAnnotation([new("switch.channels", 1, null, ExposureChange.ReIdentified)], true);

        await Announcer().AnnounceAsync(Announcement with { Exposure = annotation }, CancellationToken.None);

        await alerts.Received(1).DeviceExposureChangedAsync(Arg.Is<DeviceExposureAnnouncement>(item => item.DeviceId == Announcement.TargetDeviceId
            && item.DeviceName == "Lamp 2" && item.EndpointNumbersLost && !item.NotifyBridge && item.Annotation == annotation), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_target_that_is_not_bridged_raises_no_exposure_event()
    {
        await Announcer().AnnounceAsync(Announcement, CancellationToken.None);

        await alerts.DidNotReceiveWithAnyArgs().DeviceExposureChangedAsync(default!, default);
    }
}
