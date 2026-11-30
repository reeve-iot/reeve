using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.ViewModels;
using Reeve.Mobile.Core.ViewModels.Controls;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class DeviceDetailCommandRereadTests
{
    private const string Privacy = "camera.livestreamPrivacy";
    private static readonly DateTimeOffset T0 = new(2026, 10, 12, 10, 36, 0, TimeSpan.Zero);

    private sealed class Server
    {
        public Guid Id { get; } = Guid.NewGuid();
        public bool PrivacyOn { get; set; }
        public DateTimeOffset CapturedAt { get; set; } = T0;
        public bool CommandsLandBeforeTheReread { get; set; } = true;
        public List<bool> Sent { get; } = [];
        public int DeviceReads { get; set; }
        public int HistoryReads { get; set; }
        public Func<Task<TypedDeviceDetailResponse>>? NextDeviceRead { get; set; }
        public Exception? FailDeviceReads { get; set; }

        public List<DeviceCommandLogResponse> Commands { get; } = [];

        public TypedDeviceDetailResponse Snapshot() => Camera(Id, PrivacyOn, CapturedAt) with { RecentCommands = Commands.ToArray() };

        public FakeReeveApiClient Api() => new()
        {
            DeviceHandler = (_, _) =>
            {
                DeviceReads++;
                if (FailDeviceReads is not null)
                {
                    return Task.FromException<TypedDeviceDetailResponse>(FailDeviceReads);
                }

                if (NextDeviceRead is { } next)
                {
                    NextDeviceRead = null;
                    return next();
                }

                return Task.FromResult(Snapshot());
            },
            HistoryHandler = (id, _, _) =>
            {
                HistoryReads++;
                return Task.FromResult(TestData.CreateHistory(id));
            },
            SendCanonicalCommandHandler = (id, command, _) =>
            {
                var value = command.Values.Single().BoolValue!.Value;
                Sent.Add(value);
                if (CommandsLandBeforeTheReread)
                {
                    Land(value);
                }

                var logId = Guid.NewGuid();
                Commands.Insert(0, new DeviceCommandLogResponse(logId, command.Values[0].Key, "Accepted", "{}", null, T0, null));
                return Task.FromResult(new DeviceCommandResponse(
                    logId, id, command.Values[0].Key, "Accepted", null, T0, T0));
            },
        };

        public void Land(bool value)
        {
            PrivacyOn = value;
            CapturedAt += TimeSpan.FromSeconds(1);
        }
    }

    private static TypedDeviceDetailResponse Camera(Guid id, bool privacyOn, DateTimeOffset capturedAt) => new(
        id, $"source-{id:N}", "Garden camera", DeviceType.Camera.ToString(), "Online",
        null, null, null, null, null,
        capturedAt, capturedAt, "Fresh",
        JsonSerializer.Deserialize<JsonElement>("{}"), true, [],
        new EffectiveDeviceAccessResponse(id, true, true, "role", null),
        [], [],
        new CapabilityAvailabilityDescriptor(DeviceType.Camera,
            [new CapabilityAvailability(Privacy, CapabilityKind.Toggle, Controllable: true, "Livestream privacy")]),
        new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.OrdinalIgnoreCase)
        {
            [Privacy] = new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: privacyOn),
        });

    private static ToggleControlRow PrivacyRow(DeviceDetailViewModel sut) =>
        sut.CameraGroups.SelectMany(group => group.Rows).OfType<ToggleControlRow>().Single(row => row.Key == Privacy);

    private static Task TapPrivacy(DeviceDetailViewModel sut)
    {
        var row = PrivacyRow(sut);
        return sut.PressCapabilityAsync(row.Key, DeviceCommandValue.Toggle(row.Key, !row.IsOn));
    }

    private static DeviceStateChangedEvent Push(Guid id, bool privacyOn, DateTimeOffset capturedAt) => new(
        id, null, capturedAt, capturedAt, "Fresh",
        CanonicalState: new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.OrdinalIgnoreCase)
        {
            [Privacy] = new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: privacyOn),
        });

    [Fact]
    public async Task WithNoRealtimePushTheSwitchFollowsTheCommandSoTheNextTapTurnsItBackOff()
    {
        var server = new Server();
        var sut = new DeviceDetailViewModel(server.Api(), new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(new FakeReeveApiClient()));
        await sut.LoadAsync(server.Id);

        await TapPrivacy(sut);
        PrivacyRow(sut).IsOn.Should().BeTrue("the device confirmed the write and the re-read says so");

        await TapPrivacy(sut);
        server.Sent.Should().Equal([true, false], "a stale switch would have sent ON a second time");
        PrivacyRow(sut).IsOn.Should().BeFalse();
    }

    [Fact]
    public async Task ATapAfterDeactivateWithNoAppearingStillSendsAndFollowsTheCommand()
    {
        var server = new Server();
        var sut = new DeviceDetailViewModel(server.Api(), new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(new FakeReeveApiClient()));
        await sut.LoadAsync(server.Id);
        sut.Deactivate();

        await TapPrivacy(sut);

        server.Sent.Should().Equal([true], "the sheet is plainly on screen, so the tap is not swallowed");
        PrivacyRow(sut).IsOn.Should().BeTrue("the re-read after the command applies again once the sheet is active");
    }

    [Fact]
    public async Task WithNoRealtimePushAnOutletGangFollowsTheCommand()
    {
        const string Gang = "outlet.channels[1].isOn";
        var id = Guid.NewGuid();
        var gangOn = false;
        var sent = new List<bool>();
        TypedDeviceDetailResponse Outlet() => Camera(id, privacyOn: false, T0) with
        {
            DeviceType = DeviceType.Outlet.ToString(),
            AvailabilityDescriptor = new CapabilityAvailabilityDescriptor(DeviceType.Outlet,
                [new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, Controllable: true, "Sockets",
                    ChannelLabels: [new ChannelLabel(1, "Left"), new ChannelLabel(2, "Right")])]),
            CanonicalState = new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.OrdinalIgnoreCase)
            {
                [Gang] = new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: gangOn),
                ["outlet.channels[2].isOn"] = new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: false),
            },
        };
        var api = new FakeReeveApiClient
        {
            DeviceHandler = (_, _) => Task.FromResult(Outlet()),
            HistoryHandler = (deviceId, _, _) => Task.FromResult(TestData.CreateHistory(deviceId)),
            SendCanonicalCommandHandler = (deviceId, command, _) =>
            {
                gangOn = command.Values.Single().BoolValue!.Value;
                sent.Add(gangOn);
                return Task.FromResult(new DeviceCommandResponse(Guid.NewGuid(), deviceId, Gang, "Accepted", null, T0, T0));
            },
        };
        var sut = new DeviceDetailViewModel(api, new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(api));
        await sut.LoadAsync(id);
        ToggleControlRow GangRow() => sut.ControlRows.OfType<ChannelControlRow>().Single().Gangs.Single(gang => gang.Key == Gang);

        await sut.PressCapabilityAsync(Gang, DeviceCommandValue.Toggle(Gang, !GangRow().IsOn));
        await sut.PressCapabilityAsync(Gang, DeviceCommandValue.Toggle(Gang, !GangRow().IsOn));

        sent.Should().Equal([true, false]);
        GangRow().IsOn.Should().BeFalse();
    }

    [Fact]
    public async Task AReadThatLeftBeforeANewerPushCannotRollTheSwitchBack()
    {
        var server = new Server();
        var updates = new FakeDeviceUpdatesClient();
        var sut = new DeviceDetailViewModel(server.Api(), new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(new FakeReeveApiClient()));
        await sut.LoadAsync(server.Id);

        var inFlight = new TaskCompletionSource<TypedDeviceDetailResponse>();
        server.NextDeviceRead = () => inFlight.Task;
        var tap = TapPrivacy(sut);

        updates.RaiseDeviceStateChanged(Push(server.Id, privacyOn: false, T0 + TimeSpan.FromSeconds(5)));
        inFlight.SetResult(Camera(server.Id, privacyOn: true, T0 + TimeSpan.FromSeconds(1)));
        await tap;

        PrivacyRow(sut).IsOn.Should().BeFalse("the push is newer than what the re-read carried");
    }

    [Fact]
    public async Task APushReceivedBeforeTheReadLeftCannotHideItWhateverItsStamp()
    {
        var server = new Server();
        var updates = new FakeDeviceUpdatesClient();
        var sut = new DeviceDetailViewModel(server.Api(), new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(new FakeReeveApiClient()));
        await sut.LoadAsync(server.Id);
        updates.RaiseDeviceStateChanged(Push(server.Id, privacyOn: false, T0 + TimeSpan.FromSeconds(10)));

        await TapPrivacy(sut);

        PrivacyRow(sut).IsOn.Should().BeTrue("the read left after the push was applied, so it is the newer of the two");
    }

    [Fact]
    public async Task AStatusPushThatLandsWhileTheReadIsOnTheWireKeepsTheCommandCompleted()
    {
        var server = new Server();
        var updates = new FakeDeviceUpdatesClient();
        var sut = new DeviceDetailViewModel(server.Api(), new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(new FakeReeveApiClient()));
        await sut.LoadAsync(server.Id);

        var inFlight = new TaskCompletionSource<TypedDeviceDetailResponse>();
        server.NextDeviceRead = () => inFlight.Task;
        var tap = TapPrivacy(sut);
        var command = server.Commands.Single();

        updates.RaiseDeviceCommandStatusChanged(new DeviceCommandStatusChangedEvent(
            server.Id, command.Id, command.CommandName, "Completed", null, T0, T0 + TimeSpan.FromSeconds(1)));
        inFlight.SetResult(server.Snapshot());
        await tap;

        sut.Device!.RecentCommands.Single(c => c.Id == command.Id).Status.Should().Be("Completed");
    }

    [Fact]
    public async Task ASheetClosedWhileTheReadIsOnTheWireAppliesNothingAndArmsNoSettleRead()
    {
        var server = new Server();
        var clock = new MutableTimeProvider(T0);
        var sut = new DeviceDetailViewModel(server.Api(), new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(),
            new ViewModeService(new FakeReeveApiClient()),
            timeProvider: clock);
        await sut.LoadAsync(server.Id);

        var inFlight = new TaskCompletionSource<TypedDeviceDetailResponse>();
        server.NextDeviceRead = () => inFlight.Task;
        var tap = TapPrivacy(sut);
        sut.Dispose();
        inFlight.SetResult(server.Snapshot());
        await tap;
        server.DeviceReads = 0;
        clock.Advance(TimeSpan.FromSeconds(10));

        PrivacyRow(sut).IsOn.Should().BeFalse("nothing is applied to a sheet that is gone");
        server.DeviceReads.Should().Be(0);
    }

    [Fact]
    public async Task AnAvailabilityFlapCarriesNoStateSoItCannotHideTheReread()
    {
        var server = new Server();
        var updates = new FakeDeviceUpdatesClient();
        var sut = new DeviceDetailViewModel(server.Api(), new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(new FakeReeveApiClient()));
        await sut.LoadAsync(server.Id);

        var inFlight = new TaskCompletionSource<TypedDeviceDetailResponse>();
        server.NextDeviceRead = () => inFlight.Task;
        var tap = TapPrivacy(sut);

        updates.RaiseDeviceAvailabilityChanged(new DeviceAvailabilityChangedEvent(
            server.Id, "Online", T0 + TimeSpan.FromSeconds(5)));
        inFlight.SetResult(Camera(server.Id, privacyOn: true, T0 + TimeSpan.FromSeconds(1)));
        await tap;

        PrivacyRow(sut).IsOn.Should().BeTrue();
    }

    [Fact]
    public async Task ACommandReadsTheDeviceAndItsHistoryOnceEach()
    {
        var server = new Server();
        var sut = new DeviceDetailViewModel(server.Api(), new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(new FakeReeveApiClient()));
        await sut.LoadAsync(server.Id);
        server.DeviceReads = 0;
        server.HistoryReads = 0;

        await TapPrivacy(sut);

        server.DeviceReads.Should().Be(1);
        server.HistoryReads.Should().Be(1);
    }

    [Fact]
    public async Task AReadBackThatLandsAfterTheFirstReadIsPickedUpOnceTheDeviceHasSettled()
    {
        var server = new Server { CommandsLandBeforeTheReread = false };
        var clock = new MutableTimeProvider(T0);
        var sut = new DeviceDetailViewModel(server.Api(), new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(),
            new ViewModeService(new FakeReeveApiClient()),
            timeProvider: clock);
        await sut.LoadAsync(server.Id);

        await TapPrivacy(sut);
        PrivacyRow(sut).IsOn.Should().BeFalse("the device has not reported the write yet");

        server.Land(true);
        server.HistoryReads = 0;
        clock.Advance(TimeSpan.FromSeconds(10));

        PrivacyRow(sut).IsOn.Should().BeTrue();
        server.HistoryReads.Should().Be(0, "the settle read is for the device state, the history was already read");
    }

    [Fact]
    public async Task NoSettleReadRunsAfterTheSheetIsGone()
    {
        var server = new Server { CommandsLandBeforeTheReread = false };
        var clock = new MutableTimeProvider(T0);
        var sut = new DeviceDetailViewModel(server.Api(), new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(),
            new ViewModeService(new FakeReeveApiClient()),
            timeProvider: clock);
        await sut.LoadAsync(server.Id);
        await TapPrivacy(sut);
        server.DeviceReads = 0;

        sut.Dispose();
        clock.Advance(TimeSpan.FromSeconds(10));

        server.DeviceReads.Should().Be(0);
    }

    [Fact]
    public async Task ASettleReadCarriesAccessAndCapabilityChangesIntoTheSheet()
    {
        var server = new Server { CommandsLandBeforeTheReread = false };
        var clock = new MutableTimeProvider(T0);
        var sut = new DeviceDetailViewModel(server.Api(), new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(),
            new ViewModeService(new FakeReeveApiClient()),
            timeProvider: clock);
        await sut.LoadAsync(server.Id);
        await TapPrivacy(sut);
        var raised = new List<string?>();
        sut.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        server.NextDeviceRead = () => Task.FromResult(server.Snapshot() with
        {
            EffectiveAccess = new EffectiveDeviceAccessResponse(server.Id, true, false, "role", null),
            AvailabilityDescriptor = new CapabilityAvailabilityDescriptor(DeviceType.Camera,
            [
                new CapabilityAvailability(Privacy, CapabilityKind.Toggle, Controllable: true, "Livestream privacy"),
                new CapabilityAvailability("camera.recordingPrivacy", CapabilityKind.Toggle, Controllable: true, "Recording privacy"),
            ]),
        });
        clock.Advance(TimeSpan.FromSeconds(10));

        sut.CanControl.Should().BeFalse();
        raised.Should().Contain(nameof(DeviceDetailViewModel.CanControl));
        sut.CapabilityOptions.Select(option => option.Value).Should().Contain("camera.recordingPrivacy");
    }

    [Fact]
    public async Task AFailedReReadKeepsTheCommandOutcomeAndTheLastKnownState()
    {
        var server = new Server();
        var sut = new DeviceDetailViewModel(server.Api(), new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(new FakeReeveApiClient()));
        await sut.LoadAsync(server.Id);
        server.FailDeviceReads = new HttpRequestException("offline");

        await TapPrivacy(sut);

        sut.StatusMessage.Should().NotContain("offline", "the command succeeded; only the follow-up read failed");
        PrivacyRow(sut).IsOn.Should().BeFalse();
        sut.IsUsingOfflineData.Should().BeFalse();
    }
}
