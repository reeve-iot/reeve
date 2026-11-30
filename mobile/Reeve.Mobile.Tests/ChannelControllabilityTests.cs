using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.ViewModels;
using Reeve.Mobile.Core.ViewModels.Controls;
using Xunit;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class ChannelControllabilityTests
{
    private static TypedDeviceDetailResponse MixedSwitch(Guid id)
    {
        var detail = TestData.CreateSwitchDeviceDetail(id, gangCount: 1);
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Switch,
        [
            new CapabilityAvailability("switch.channels", CapabilityKind.Channel, true, "Channels")
            {
                Channels = [new ChannelDeclaration(3, "relay", "Relay"), new ChannelDeclaration(8, "input", "Input", Controllable: false)],
            },
        ]);
        var state = new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.OrdinalIgnoreCase)
        {
            ["switch.channels[3].isOn"] = new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: true),
            ["switch.channels[8].isOn"] = new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: true),
        };
        return detail with { AvailabilityDescriptor = descriptor, CanonicalState = state };
    }

    private static (DeviceDetailViewModel Sut, List<DeviceCommand> Commands) Load(Guid id)
    {
        var commands = new List<DeviceCommand>();
        var api = new FakeReeveApiClient
        {
            DeviceHandler = (deviceId, _) => Task.FromResult(MixedSwitch(deviceId)),
            HistoryHandler = (deviceId, _, _) => Task.FromResult(TestData.CreateHistory(deviceId)),
            SendCanonicalCommandHandler = (deviceId, command, _) =>
            {
                commands.Add(command);
                return Task.FromResult(new DeviceCommandResponse(Guid.NewGuid(), deviceId, command.Values[0].Key, "Accepted", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            },
        };
        var sut = new DeviceDetailViewModel(api, new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(api));
        return (sut, commands);
    }

    [Fact]
    public async Task Turn_all_off_commands_only_controllable_gangs()
    {
        var id = Guid.NewGuid();
        var (sut, commands) = Load(id);
        await sut.LoadAsync(id);

        await sut.TurnAllOffCommand.ExecuteAsync(null);

        commands.SelectMany(c => c.Values).Select(v => v.Key).Should().Equal("switch.channels[3].isOn");
    }

    [Fact]
    public async Task Capability_picker_omits_non_controllable_gangs()
    {
        var id = Guid.NewGuid();
        var (sut, _) = Load(id);
        await sut.LoadAsync(id);

        sut.CapabilityOptions.Select(o => o.Value).Should().NotContain("switch.channels[8].isOn");
    }

    [Fact]
    public void Row_builder_preserves_channel_numbers_and_disables_read_only_gangs()
    {
        var result = DeviceControlRowBuilder.Build(MixedSwitch(Guid.NewGuid()), canControl: true, _ => Task.CompletedTask);

        var gangs = result.Controls.OfType<ChannelControlRow>().Single().Gangs;
        gangs.Select(g => (g.Key, g.IsControllable)).Should().Equal(
            ("switch.channels[3].isOn", true), ("switch.channels[8].isOn", false));
    }
}
