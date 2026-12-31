using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.ViewModels;
using System.Text.Json;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class SignalRIntegrationTests
{
    [Fact]
    public async Task HomeViewModel_should_update_device_state_when_signalr_event_received()
    {
        var deviceId = Guid.NewGuid();
        var device = TestData.CreateTypedDeviceSummary(deviceId, null, null, null, "Lights");
        var apiClient = new FakeReeveApiClient
        {
            DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>([device])
        };
        var updatesClient = new FakeDeviceUpdatesClient();
        var sut = new HomeViewModel(apiClient, TestLists.For(apiClient, updatesClient), new FakeOfflineCacheStore(), new FakeNavigator(), updatesClient, new ViewModeService(apiClient));
        await sut.InitializeAsync();

        var canonicalState = new Dictionary<string, CanonicalCapabilityStateValue?>
        {
            ["light.isOn"] = new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: true),
        };
        var eventArgs = new DeviceStateChangedEvent(
            deviceId,
            null,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            "Fresh",
            "Light",
            CanonicalState: canonicalState);

        updatesClient.RaiseDeviceStateChanged(eventArgs);

        var updated = sut.VisibleDevices.Single();
        updated.CanonicalState.Should().NotBeNull();
        var isOn = updated.CanonicalState!["light.isOn"];
        isOn.Should().NotBeNull();
        isOn!.Kind.Should().Be(CapabilityKind.Toggle);
        isOn.Toggle.Should().BeTrue();
    }

    [Fact]
    public async Task DeviceDetailViewModel_should_update_state_when_signalr_event_received()
    {
        var deviceId = Guid.NewGuid();
        var apiClient = new FakeReeveApiClient();
        var updatesClient = new FakeDeviceUpdatesClient();
        var sut = new DeviceDetailViewModel(apiClient, new FakeOfflineCacheStore(), new FakeNavigator(), updatesClient, new ViewModeService(apiClient));
        await sut.LoadAsync(deviceId);

        var newState = JsonSerializer.Deserialize<JsonElement>("{\"state\":\"ON\",\"brightness\":80}");
        var eventArgs = new DeviceStateChangedEvent(
            deviceId,
            newState,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            "Fresh",
            "Light");

        updatesClient.RaiseDeviceStateChanged(eventArgs);

        sut.Device!.State.Should().Be(newState);
        sut.StateEntries.Should().Contain(e => e.Key == "state" && e.Value == "ON");
        sut.StateEntries.Should().Contain(e => e.Key == "brightness" && e.Value == "80");
    }

    [Fact]
    public async Task DeviceDetailViewModel_should_update_command_status_when_signalr_event_received()
    {
        var deviceId = Guid.NewGuid();
        var commandLogId = Guid.NewGuid();
        var initialCommand = new DeviceCommandLogResponse(commandLogId, "TurnOn", "Pending", null, null, DateTimeOffset.UtcNow, null);

        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateDeviceDetail(id) with { RecentCommands = [initialCommand] })
        };
        var updatesClient = new FakeDeviceUpdatesClient();
        var sut = new DeviceDetailViewModel(apiClient, new FakeOfflineCacheStore(), new FakeNavigator(), updatesClient, new ViewModeService(apiClient));
        await sut.LoadAsync(deviceId);

        var eventArgs = new DeviceCommandStatusChangedEvent(
            deviceId,
            commandLogId,
            "TurnOn",
            "Completed",
            null,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);

        updatesClient.RaiseDeviceCommandStatusChanged(eventArgs);

        sut.Device!.RecentCommands.Single(c => c.Id == commandLogId).Status.Should().Be("Completed");
    }
}
