using AwesomeAssertions;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public class BackgroundDeliveryControllerTests
{
    [Fact]
    public async Task SetEnabledAsync_PersistsBeforeTheCoordinatorReads()
    {
        var settings = new FakeSettingsService();
        var coordinator = new RecordingBackgroundServiceCoordinator(settings);

        await new BackgroundDeliveryController(settings, coordinator).SetEnabledAsync(true, default);

        coordinator.Seen.Should().ContainSingle().Which.NotifyWhenClosed.Should().BeTrue(
            "the coordinator decides from the store — applying before persisting would apply the previous choice");
        (await settings.GetNotifyWhenClosedEnabledAsync()).Should().BeTrue(
            "AppLifecycleManager reads this store on suspend — an applied-but-unpersisted switch dies with the process");
    }

    [Fact]
    public async Task SetEnabledAsync_TurningItOff_PersistsAndApplies()
    {
        var settings = new FakeSettingsService();
        var coordinator = new RecordingBackgroundServiceCoordinator(settings);
        var sut = new BackgroundDeliveryController(settings, coordinator);

        await sut.SetEnabledAsync(true, default);
        await sut.SetEnabledAsync(false, default);

        coordinator.Seen[^1].NotifyWhenClosed.Should().BeFalse();
    }

    [Fact]
    public async Task ApplyAsync_ReachesTheCoordinatorEveryTime()
    {
        var coordinator = new RecordingBackgroundServiceCoordinator();
        var sut = new BackgroundDeliveryController(new FakeSettingsService(), coordinator);

        await sut.ApplyAsync(default);
        await sut.ApplyAsync(default);

        coordinator.Applies.Should().Be(2, "suppressing repeats is the coordinator's job, which compares whole job sets");
    }
}
