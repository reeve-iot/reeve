using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.ViewModels;
using Reeve.Mobile.Core.ViewModels.Climate;

namespace Reeve.Mobile.Tests;

public sealed class ClimateSheetViewModelTests
{
    private sealed class CommandLog : List<(Guid Id, DeviceCommand Command)>
    {
        private readonly Signal signal = new();

        public new void Add((Guid Id, DeviceCommand Command) command)
        {
            base.Add(command);
            signal.Raise();
        }

        public void Watch(ClimateSheetModel climate) => climate.PropertyChanged += (_, _) => signal.Raise();

        public Task UntilAsync(Func<bool> condition) => signal.UntilAsync(condition);
    }

    private static async Task<(DeviceDetailViewModel Sut, FakeReeveApiClient Api, FakeDeviceUpdatesClient Updates, CommandLog Commands)> OpenAsync(TypedDeviceDetailResponse detail)
    {
        var commands = new CommandLog();
        var api = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(detail with { Id = id }),
            SendCanonicalCommandHandler = (id, command, _) =>
            {
                commands.Add((id, command));
                return Task.FromResult(new DeviceCommandResponse(Guid.NewGuid(), id, command.Values[0].Key, "Accepted", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            },
        };
        var updates = new FakeDeviceUpdatesClient();
        var sut = new DeviceDetailViewModel(api, new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(api));
        commands.Watch(sut.Climate);
        await sut.LoadAsync(Guid.NewGuid());
        return (sut, api, updates, commands);
    }

    [Fact]
    public async Task An_air_conditioner_gets_the_climate_sheet_with_its_declared_parts()
    {
        var (sut, _, _, _) = await OpenAsync(ClimateFixtures.AirConditioner());

        sut.SheetKind.Should().Be(DeviceSheetKind.Climate);
        sut.Climate.HasSetpoint.Should().BeTrue();
        sut.Climate.HasModes.Should().BeTrue();
        sut.Climate.Extras.Should().HaveCount(4);
        sut.Dispose();
    }

    [Fact]
    public async Task A_climate_device_with_nothing_to_change_is_a_reading_and_has_no_climate_controls()
    {
        var detail = ClimateFixtures.AirConditioner(readOnly: [ClimateKeys.Target, ClimateKeys.Mode, ClimateKeys.Fan, ClimateKeys.Swing, ClimateKeys.SwingHorizontal, ClimateKeys.Preset]);
        var (sut, _, _, _) = await OpenAsync(detail);

        sut.SheetKind.Should().NotBe(DeviceSheetKind.Climate);
        sut.Climate.HasSetpoint.Should().BeFalse();
        sut.Climate.HasModes.Should().BeFalse();
        sut.Dispose();
    }

    [Fact]
    public async Task A_light_has_no_climate_controls()
    {
        var (sut, _, _, _) = await OpenAsync(TestData.CreateDeviceDetail(Guid.NewGuid()));

        sut.SheetKind.Should().Be(DeviceSheetKind.Control);
        sut.Climate.HasSetpoint.Should().BeFalse();
        sut.Dispose();
    }

    [Fact]
    public async Task A_chosen_mode_goes_to_this_device_as_a_climate_command()
    {
        var (sut, _, _, commands) = await OpenAsync(ClimateFixtures.AirConditioner());
        var device = sut.Device!.Id;

        sut.Climate.Modes!.Options.Single(o => o.Token == "heat").SelectCommand.Execute(null);
        await commands.UntilAsync(() => commands.Count == 1);

        commands[0].Id.Should().Be(device);
        commands[0].Command.DeviceType.Should().Be(DeviceType.Climate);
        commands[0].Command.Values.Single().Should().Be(DeviceCommandValue.Enum(ClimateKeys.Mode, "heat"));
        sut.Dispose();
    }

    [Theory]
    [InlineData("Failed")]
    [InlineData("Rejected")]
    public async Task A_command_the_server_does_not_accept_returns_the_control_and_shows_a_notice(string status)
    {
        var (sut, api, _, commands) = await OpenAsync(ClimateFixtures.AirConditioner());
        api.SendCanonicalCommandHandler = (id, command, _) =>
            Task.FromResult(new DeviceCommandResponse(Guid.NewGuid(), id, command.Values[0].Key, status, "no", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));

        sut.Climate.Modes!.Options.Single(o => o.Token == "dry").SelectCommand.Execute(null);
        await commands.UntilAsync(() => sut.Climate.HasNotice);

        sut.Climate.Modes.Options.Single(o => o.IsSelected).Token.Should().Be("cool");
        sut.Dispose();
    }

    [Fact]
    public async Task A_command_that_times_out_does_not_crash_and_returns_the_control()
    {
        var (sut, api, _, commands) = await OpenAsync(ClimateFixtures.AirConditioner());
        api.SendCanonicalCommandHandler = (_, _, _) => throw new TimeoutException();

        sut.Climate.Extras.Single(e => e.Key == ClimateKeys.Fan).Select("high");
        await commands.UntilAsync(() => sut.Climate.HasNotice);

        sut.Climate.Extras.Single(e => e.Key == ClimateKeys.Fan).Selected.Should().Be("auto");
        sut.Dispose();
    }

    [Fact]
    public async Task A_write_the_server_refused_says_so_and_a_command_cancelled_underneath_is_a_refusal()
    {
        var (sut, api, _, commands) = await OpenAsync(ClimateFixtures.AirConditioner());
        api.SendCanonicalCommandHandler = (_, _, _) => throw new WriteRefusedException();

        sut.Climate.Modes!.Options.Single(o => o.Token == "dry").SelectCommand.Execute(null);
        await commands.UntilAsync(() => sut.Climate.HasNotice);
        sut.Climate.Notice.Should().Be(WriteOutcomeHandler.RefusedNotice);

        api.SendCanonicalCommandHandler = (_, _, _) => throw new OperationCanceledException();
        sut.Climate.Modes.Options.Single(o => o.Token == "heat").SelectCommand.Execute(null);
        await commands.UntilAsync(() => sut.Climate.Notice == ClimateInput<string>.NotAccepted);
        sut.Dispose();
    }

    [Fact]
    public async Task A_pushed_state_moves_the_dial_and_the_badge()
    {
        var (sut, _, updates, _) = await OpenAsync(ClimateFixtures.AirConditioner(mode: "cool", running: "cool", target: 26));
        var pushed = ClimateFixtures.AirConditioner(mode: "heat", running: "heat", target: 22);

        updates.RaiseDeviceStateChanged(new DeviceStateChangedEvent(
            sut.Device!.Id, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "Fresh", "Climate", pushed.AvailabilityDescriptor, pushed.CanonicalState));

        sut.Climate.Setpoint!.Value.Should().Be(22);
        sut.Climate.Badge.Should().Be("Heating");
        sut.Dispose();
    }

    [Fact]
    public async Task Closing_the_sheet_sends_the_change_still_waiting()
    {
        var (sut, _, _, commands) = await OpenAsync(ClimateFixtures.AirConditioner());

        sut.Climate.Setpoint!.Nudge(1);
        sut.Deactivate();

        await commands.UntilAsync(() => commands.Count == 1);
        commands[0].Command.Values.Single().NumberValue.Should().Be(26.5);
        sut.Dispose();
    }

    [Fact]
    public async Task A_refusal_that_arrives_after_the_sheet_closed_is_posted_to_the_app_notices()
    {
        var detail = ClimateFixtures.AirConditioner();
        var answer = new TaskCompletionSource<DeviceCommandResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var signal = new Signal();
        var sent = 0;
        var api = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(detail with { Id = id }),
            SendCanonicalCommandHandler = (_, _, _) =>
            {
                sent++;
                signal.Raise();
                return answer.Task;
            },
        };
        var notices = new RecordingNotices(signal);
        var sut = new DeviceDetailViewModel(api, new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(api), notices: notices);
        var device = Guid.NewGuid();
        await sut.LoadAsync(device);

        sut.Climate.Modes!.Options.Single(o => o.Token == "heat").SelectCommand.Execute(null);
        await signal.UntilAsync(() => sent == 1);
        sut.Deactivate();
        answer.SetResult(new DeviceCommandResponse(Guid.NewGuid(), device, ClimateKeys.Mode, "Rejected", "no", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));

        await signal.UntilAsync(() => notices.Posted.Count == 1);
        notices.Posted.Single().Should().StartWith("Living room AC: ");
        sut.Climate.HasNotice.Should().BeFalse();
        sut.Dispose();
    }

    [Fact]
    public async Task A_critical_mode_is_not_sent_from_the_climate_sheet_and_full_controls_open_the_control_sheet()
    {
        var (sut, _, _, commands) = await OpenAsync(ClimateFixtures.AirConditioner(critical: [ClimateKeys.Mode]));

        sut.Climate.Modes!.Select("heat");
        commands.Should().BeEmpty("a critical choice is refused as it is made, before anything is sent");
        sut.Climate.OffersFullControls.Should().BeTrue();
        sut.IsFullControlsOpen.Should().BeFalse();

        sut.OpenFullControlsCommand.Execute(null);

        sut.SheetKind.Should().Be(DeviceSheetKind.Control);
        sut.IsFullControlsOpen.Should().BeTrue();
        sut.Climate.HasModes.Should().BeFalse("the climate controls are released while the Control sheet stands in");

        sut.CloseFullControlsCommand.Execute(null);

        sut.SheetKind.Should().Be(DeviceSheetKind.Climate);
        sut.IsFullControlsOpen.Should().BeFalse();
        sut.Climate.HasModes.Should().BeTrue();
        sut.Dispose();
    }

    [Fact]
    public async Task On_the_control_sheet_a_critical_mode_still_asks_before_it_is_sent()
    {
        var (sut, _, _, commands) = await OpenAsync(ClimateFixtures.AirConditioner(critical: [ClimateKeys.Mode]));
        sut.OpenFullControlsCommand.Execute(null);
        var heat = DeviceCommandValue.Enum(ClimateKeys.Mode, "heat");

        await sut.PressCapabilityAsync(ClimateKeys.Mode, heat);

        commands.Should().BeEmpty();
        sut.IsArmedFor(ClimateKeys.Mode).Should().BeTrue();

        await sut.ConfirmPendingAsync();

        commands.Should().ContainSingle().Which.Command.Values.Single().Should().Be(heat);
        sut.Dispose();
    }

    [Fact]
    public async Task A_change_waiting_on_the_climate_sheet_is_sent_when_full_controls_open()
    {
        var (sut, _, _, commands) = await OpenAsync(ClimateFixtures.AirConditioner(critical: [ClimateKeys.Mode]));

        sut.Climate.Extras.Single(e => e.Key == ClimateKeys.Fan).Select("high");
        sut.OpenFullControlsCommand.Execute(null);

        await commands.UntilAsync(() => commands.Count == 1);
        commands[0].Command.Values.Single().Should().Be(DeviceCommandValue.Enum(ClimateKeys.Fan, "high"));
        sut.Dispose();
    }

    [Fact]
    public async Task Without_a_critical_part_there_are_no_full_controls_to_open()
    {
        var (sut, _, _, _) = await OpenAsync(ClimateFixtures.AirConditioner());

        sut.Climate.OffersFullControls.Should().BeFalse();
        sut.OpenFullControlsCommand.Execute(null);

        sut.SheetKind.Should().Be(DeviceSheetKind.Climate);
        sut.IsFullControlsOpen.Should().BeFalse();
        sut.Dispose();
    }

    [Fact]
    public async Task Full_controls_end_when_the_sheet_closes()
    {
        var (sut, _, _, _) = await OpenAsync(ClimateFixtures.AirConditioner(critical: [ClimateKeys.Mode]));
        var device = sut.Device!.Id;
        sut.OpenFullControlsCommand.Execute(null);

        sut.Deactivate();
        await sut.LoadAsync(device);

        sut.SheetKind.Should().Be(DeviceSheetKind.Climate);
        sut.IsFullControlsOpen.Should().BeFalse();
        sut.Dispose();
    }

    [Fact]
    public async Task Full_controls_end_when_another_device_is_loaded()
    {
        var (sut, _, _, _) = await OpenAsync(ClimateFixtures.AirConditioner(critical: [ClimateKeys.Mode]));
        sut.OpenFullControlsCommand.Execute(null);

        await sut.LoadAsync(Guid.NewGuid());

        sut.SheetKind.Should().Be(DeviceSheetKind.Climate);
        sut.IsFullControlsOpen.Should().BeFalse();
        sut.Dispose();
    }

    [Fact]
    public async Task A_push_while_full_controls_are_open_keeps_the_control_sheet()
    {
        var (sut, _, updates, _) = await OpenAsync(ClimateFixtures.AirConditioner(critical: [ClimateKeys.Mode]));
        sut.OpenFullControlsCommand.Execute(null);
        var pushed = ClimateFixtures.AirConditioner(critical: [ClimateKeys.Mode], mode: "heat", running: "heat", target: 22);

        updates.RaiseDeviceStateChanged(new DeviceStateChangedEvent(
            sut.Device!.Id, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "Fresh", "Climate", pushed.AvailabilityDescriptor, pushed.CanonicalState));

        sut.SheetKind.Should().Be(DeviceSheetKind.Control);
        sut.IsFullControlsOpen.Should().BeTrue();
        sut.Dispose();
    }

    private sealed class RecordingNotices(Signal signal) : IAppNotices
    {
        public List<string> Posted { get; } = [];

        public void Post(string message)
        {
            Posted.Add(message);
            signal.Raise();
        }
    }
}
