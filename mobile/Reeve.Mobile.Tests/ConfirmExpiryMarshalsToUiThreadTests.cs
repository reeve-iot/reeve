using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.ViewModels;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class ConfirmExpiryMarshalsToUiThreadTests
{
    private const string CriticalKey = "alarm.systemMode";
    private static readonly TimeSpan ConfirmWindow = TimeSpan.FromSeconds(4);

    private static FakeReeveApiClient CriticalEnumApi()
    {
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light,
        [
            new CapabilityAvailability(CriticalKey, CapabilityKind.Enum, Controllable: true, "System mode",
                AllowedTokens: ["arm", "disarm"], IsCritical: true),
        ]);

        return new FakeReeveApiClient
        {
            DeviceHandler = (id, _) =>
                Task.FromResult(TestData.CreateDeviceDetail(id, canControl: true) with { AvailabilityDescriptor = descriptor }),
        };
    }

    [Fact]
    public async Task Confirm_expiry_marshals_the_bound_state_mutation_through_the_main_thread_dispatcher()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 7, 24, 12, 0, 0, TimeSpan.Zero));
        var dispatcher = new FakeMainThreadDispatcher { Defer = true };

        var sut = new DeviceDetailViewModel(
            CriticalEnumApi(), new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(),
            new ViewModeService(new FakeReeveApiClient()),
            timeProvider: clock, mainThreadDispatcher: dispatcher, confirmWindow: ConfirmWindow);
        await sut.LoadAsync(Guid.NewGuid());

        await sut.PressCapabilityAsync(CriticalKey, DeviceCommandValue.Enum(CriticalKey, "disarm"));
        sut.ShowConfirm.Should().BeTrue("the critical capability armed the inline Confirm? on the first press");
        sut.PendingConfirmKey.Should().Be(CriticalKey);
        dispatcher.PostCount.Should().Be(0, "arming happens inline — only the timer-thread expiry marshals through the dispatcher");

        clock.Advance(ConfirmWindow + TimeSpan.FromSeconds(1));

        dispatcher.PostCount.Should().Be(1,
            "the confirm-expiry timer callback must route its ShowConfirm/PendingConfirmKey mutation through " +
            "IMainThreadDispatcher.Post — mutating bound state on the timer's ThreadPool thread crashes MAUI " +
            "with CalledFromWrongThreadException");
        sut.ShowConfirm.Should().BeTrue(
            "the timer callback must NOT mutate the data-bound ShowConfirm directly — it only POSTS the lapse, so the " +
            "state stays armed until the dispatcher runs the marshalled callback on the UI thread");
        sut.PendingConfirmKey.Should().Be(CriticalKey, "PendingConfirmKey is likewise only cleared via the marshalled callback");

        dispatcher.DrainPending();

        sut.ShowConfirm.Should().BeFalse("once the marshalled lapse runs on the UI thread the Confirm? affordance expires");
        sut.PendingConfirmKey.Should().BeNull("the marshalled lapse clears the armed key");
    }
}
