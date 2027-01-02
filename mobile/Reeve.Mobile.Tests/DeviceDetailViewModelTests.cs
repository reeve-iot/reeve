using System.Globalization;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Contracts;
using Reeve.Contracts.Common;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.BabyMonitor;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.Scenes;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.ViewModels;
using Reeve.Mobile.Core.ViewModels.Controls;

namespace Reeve.Mobile.Tests;

public sealed class DeviceDetailViewModelTests
{
    [Fact]
    public async Task A_failed_command_shows_its_message()
    {
        var id = Guid.NewGuid();
        var api = new FakeReeveApiClient
        {
            DeviceHandler = (deviceId, _) => Task.FromResult(TestData.CreateDeviceDetail(deviceId, canControl: true)),
            HistoryHandler = (deviceId, _, _) => Task.FromResult(TestData.CreateHistory(deviceId)),
            SendCanonicalCommandHandler = (_, _, _) => throw new ApiException(503, "The server is busy.")
        };
        var sut = new DeviceDetailViewModel(api, new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(api));
        await sut.LoadAsync(id);

        await sut.PressCapabilityAsync("light.brightness", DeviceCommandValue.Number("light.brightness", 75));

        sut.StatusMessage.Should().Be("The server is busy.");
    }

    [Fact]
    public async Task LoadAsync_should_disable_control_for_view_only_access()
    {
        var deviceId = Guid.NewGuid();
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateDeviceDetail(id, canControl: false)),
            HistoryHandler = (id, _, _) => Task.FromResult(TestData.CreateHistory(id))
        };

        var sut = new DeviceDetailViewModel(apiClient, new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(apiClient));
        await sut.LoadAsync(deviceId);

        sut.Device.Should().NotBeNull();
        sut.CanControl.Should().BeFalse();
        sut.CapabilityOptions.Should().BeEmpty();
    }

    [Fact]
    public async Task A_press_sends_a_canonical_number_command_for_a_capability_that_is_not_critical()
    {
        var deviceId = Guid.NewGuid();
        DeviceCommand? capturedCommand = null;
        var commandLog = new List<DeviceCommandLogResponse>();
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateDeviceDetail(id, canControl: true) with { RecentCommands = commandLog.ToArray() }),
            HistoryHandler = (id, _, _) => Task.FromResult(TestData.CreateHistory(id)),
            SendCanonicalCommandHandler = (id, command, _) =>
            {
                capturedCommand = command;
                var response = new Reeve.Contracts.DeviceCommandResponse(Guid.NewGuid(), id, command.Values[0].Key, "Accepted", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
                commandLog.Insert(0, new DeviceCommandLogResponse(response.CommandLogId, response.CommandName, response.Status, "{}", null, response.CreatedAtUtc, response.CompletedAtUtc));
                return Task.FromResult(response);
            }
        };

        var sut = new DeviceDetailViewModel(apiClient, new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(apiClient));
        await sut.LoadAsync(deviceId);

        await sut.PressCapabilityAsync("light.brightness", DeviceCommandValue.Number("light.brightness", 75));

        capturedCommand.Should().NotBeNull();
        capturedCommand!.DeviceType.Should().Be(DeviceType.Light);
        var value = capturedCommand.Values.Should().ContainSingle().Subject;
        value.Key.Should().Be("light.brightness");
        value.Kind.Should().Be(CapabilityKind.Number);
        value.NumberValue.Should().Be(75);
        value.BoolValue.Should().BeNull();
        sut.StatusMessage.ToLowerInvariant().Should().Contain("accepted");
        sut.Device!.RecentCommands.Should().ContainSingle(command => command.CommandName == "light.brightness");
    }

    [Fact]
    public async Task Timeline_formats_numeric_telemetry_with_unit_using_invariant_culture()
    {
        var deviceId = Guid.NewGuid();
        var history = new DeviceHistoryResponse(
            deviceId,
            DateTimeOffset.UtcNow.AddHours(-1),
            DateTimeOffset.UtcNow,
            [new DeviceTelemetrySampleResponse(Guid.NewGuid(), DateTimeOffset.UtcNow, "temperature", 21.5, null, null, "°C", "good")],
            []);
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateDeviceDetail(id, canControl: true)),
            HistoryHandler = (_, _, _) => Task.FromResult(history),
        };
        var sut = new DeviceDetailViewModel(apiClient, new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(apiClient));

        var original = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("pl-PL");
        try
        {
            await sut.LoadAsync(deviceId);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }

        sut.TimelineEntries.Should().Contain(entry => entry.Detail == "21.5 °C");
        sut.TimelineEntries.Should().NotContain(entry => entry.Detail == "21,5 °C");
    }

    [Fact]
    public async Task A_press_sends_a_canonical_toggle_command_for_an_on_off_capability()
    {
        var deviceId = Guid.NewGuid();
        DeviceCommand? capturedCommand = null;
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateDeviceDetail(id, canControl: true)),
            HistoryHandler = (id, _, _) => Task.FromResult(TestData.CreateHistory(id)),
            SendCanonicalCommandHandler = (id, command, _) =>
            {
                capturedCommand = command;
                return Task.FromResult(new Reeve.Contracts.DeviceCommandResponse(Guid.NewGuid(), id, command.Values[0].Key, "Accepted", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            }
        };

        var sut = new DeviceDetailViewModel(apiClient, new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(apiClient));
        await sut.LoadAsync(deviceId);

        await sut.PressCapabilityAsync("light.isOn", DeviceCommandValue.Toggle("light.isOn", true));

        capturedCommand.Should().NotBeNull();
        var value = capturedCommand!.Values.Should().ContainSingle().Subject;
        value.Key.Should().Be("light.isOn");
        value.Kind.Should().Be(CapabilityKind.Toggle);
        value.BoolValue.Should().BeTrue();
        value.NumberValue.Should().BeNull();
    }

    [Fact]
    public async Task LoadAsync_should_fall_back_to_cached_device_data_when_live_requests_fail()
    {
        var deviceId = Guid.NewGuid();
        var cache = new FakeOfflineCacheStore();
        cache.Devices[deviceId] = new Reeve.Mobile.Core.Models.DeviceSnapshot(
            deviceId,
            TestData.CreateDeviceDetail(deviceId, canControl: true),
            TestData.CreateHistory(deviceId),
            DateTimeOffset.UtcNow.AddMinutes(-5));
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (_, _) => throw new InvalidOperationException("offline")
        };

        var sut = new DeviceDetailViewModel(apiClient, cache, new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(apiClient));
        await sut.LoadAsync(deviceId);

        sut.IsUsingOfflineData.Should().BeTrue();
        sut.Device.Should().NotBeNull();
        sut.StatusMessage.Should().Contain("Showing cached device data");
        sut.StateEntries.Should().NotBeEmpty();
        sut.TimelineEntries.Should().NotBeEmpty();
    }

    [Fact]
    public async Task GoBackCommand_should_delegate_navigation_to_the_app_navigator()
    {
        var navigator = new FakeNavigator();
        var sut = new DeviceDetailViewModel(new FakeReeveApiClient(), new FakeOfflineCacheStore(), navigator, new FakeDeviceUpdatesClient(), new ViewModeService(new FakeReeveApiClient()));

        await sut.GoBackCommand.ExecuteAsync(null);

        navigator.LastRoute.Should().Be("back");
    }

    [Fact]
    public async Task LoadAsync_should_expose_one_per_gang_toggle_option_for_a_multi_gang_switch()
    {
        var deviceId = Guid.NewGuid();
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateSwitchDeviceDetail(
                id, gangCount: 2, labels: ["Left", "Right"], onGangs: new HashSet<int> { 0 })),
            HistoryHandler = (id, _, _) => Task.FromResult(TestData.CreateHistory(id))
        };

        var sut = new DeviceDetailViewModel(apiClient, new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(apiClient));
        await sut.LoadAsync(deviceId);

        sut.CapabilityOptions.Select(option => option.Value)
            .Should().Equal("switch.channels[0].isOn", "switch.channels[1].isOn");
        sut.CapabilityOptions.Select(option => option.Label).Should().Equal("Left", "Right");
        sut.CapabilityOptions.Select(option => option.Value).Should().NotContain("switch.channels");
    }

    [Fact]
    public async Task A_press_commits_the_targeted_gang_for_a_multi_gang_switch()
    {
        var deviceId = Guid.NewGuid();
        DeviceCommand? capturedCommand = null;
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateSwitchDeviceDetail(
                id, gangCount: 2, labels: ["Left", "Right"], onGangs: new HashSet<int> { 0 })),
            HistoryHandler = (id, _, _) => Task.FromResult(TestData.CreateHistory(id)),
            SendCanonicalCommandHandler = (id, command, _) =>
            {
                capturedCommand = command;
                return Task.FromResult(new Reeve.Contracts.DeviceCommandResponse(Guid.NewGuid(), id, command.Values[0].Key, "Accepted", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            }
        };

        var sut = new DeviceDetailViewModel(apiClient, new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(apiClient));
        await sut.LoadAsync(deviceId);

        await sut.PressCapabilityAsync("switch.channels[1].isOn", DeviceCommandValue.Toggle("switch.channels[1].isOn", true));

        capturedCommand.Should().NotBeNull();
        capturedCommand!.DeviceType.Should().Be(DeviceType.Switch);
        var value = capturedCommand.Values.Should().ContainSingle().Subject;
        value.Key.Should().Be("switch.channels[1].isOn");
        value.Kind.Should().Be(CapabilityKind.Toggle);
        value.BoolValue.Should().BeTrue();
    }

    [Fact]
    public async Task SingleGangSwitch_without_descriptor_channels_exposes_no_channel_option()
    {
        var deviceId = Guid.NewGuid();
        DeviceCommand? capturedCommand = null;
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateSwitchDeviceDetail(id, gangCount: 1)),
            HistoryHandler = (id, _, _) => Task.FromResult(TestData.CreateHistory(id)),
            SendCanonicalCommandHandler = (id, command, _) =>
            {
                capturedCommand = command;
                return Task.FromResult(new Reeve.Contracts.DeviceCommandResponse(Guid.NewGuid(), id, command.Values[0].Key, "Accepted", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            }
        };

        var sut = new DeviceDetailViewModel(apiClient, new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(apiClient));
        await sut.LoadAsync(deviceId);

        sut.CapabilityOptions.Should().BeEmpty();
        capturedCommand.Should().BeNull();
    }

    private static DeviceDetailViewModel BuildSut(
        FakeReeveApiClient apiClient,
        TimeProvider? timeProvider = null,
        IFavouritesService? favourites = null,
        IChangeStripPresenter? changeStrip = null,
        IAppNotices? notices = null) =>
        new(apiClient, new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(apiClient), favourites, changeStrip, timeProvider, notices: notices);

    [Fact]
    public async Task A_device_that_goes_offline_on_an_open_sheet_offers_nothing_to_press_until_it_is_back()
    {
        var updates = new FakeDeviceUpdatesClient();
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateSwitchDeviceDetail(
                id, gangCount: 2, labels: ["Left", "Right"], onGangs: new HashSet<int> { 0 })),
        };
        var sut = new DeviceDetailViewModel(apiClient, new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(apiClient));
        var deviceId = Guid.NewGuid();
        await sut.LoadAsync(deviceId);
        var definition = sut.Device!.AvailabilityDescriptor!;

        updates.RaiseDeviceAvailabilityChanged(new DeviceAvailabilityChangedEvent(deviceId, "Offline", DateTimeOffset.UtcNow));
        updates.Redefine(apiClient, sut.Device! with { AvailabilityDescriptor = definition, Availability = "Offline" });

        sut.ControlRows.Should().BeEmpty();
        sut.CapabilityOptions.Should().BeEmpty();

        var back = sut.Device! with { Availability = "Online" };
        apiClient.DeviceHandler = (_, _) => Task.FromResult(back);
        updates.RaiseDeviceAvailabilityChanged(new DeviceAvailabilityChangedEvent(deviceId, "Online", DateTimeOffset.UtcNow));

        sut.ControlRows.Should().ContainSingle();
        sut.CapabilityOptions.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_vacuum_that_goes_offline_on_an_open_sheet_offers_no_verbs_until_it_is_back()
    {
        var updates = new FakeDeviceUpdatesClient();
        var descriptor = new CapabilityAvailabilityDescriptor(
            DeviceType.Vacuum,
            [new CapabilityAvailability(VacuumSheet.CommandKey, CapabilityKind.Enum, Controllable: true, "Command", AllowedTokens: [VacuumCommandTokens.Start])]);
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateDeviceDetail(id, canControl: true) with
            {
                DeviceType = "Vacuum",
                AvailabilityDescriptor = descriptor,
            }),
        };
        var sut = new DeviceDetailViewModel(apiClient, new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(apiClient));
        var deviceId = Guid.NewGuid();
        await sut.LoadAsync(deviceId);
        sut.Vacuum.Sheet.CanAct.Should().BeTrue();

        updates.RaiseDeviceAvailabilityChanged(new DeviceAvailabilityChangedEvent(deviceId, "Offline", DateTimeOffset.UtcNow));

        sut.Vacuum.Sheet.CanAct.Should().BeFalse();

        updates.RaiseDeviceAvailabilityChanged(new DeviceAvailabilityChangedEvent(deviceId, "Online", DateTimeOffset.UtcNow));

        sut.Vacuum.Sheet.CanAct.Should().BeTrue();
    }

    private static TypedDeviceDetailResponse CreateReadingDeviceDetail(Guid id)
    {
        var descriptor = new CapabilityAvailabilityDescriptor(
            DeviceType.Sensor,
            [new CapabilityAvailability("sensor.temperature", CapabilityKind.Number, Controllable: false, "Temperature", Unit: "°C")]);
        var state = new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.OrdinalIgnoreCase)
        {
            ["sensor.temperature"] = new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: 21.5),
        };
        return TestData.CreateDeviceDetail(id, canControl: false) with { AvailabilityDescriptor = descriptor, CanonicalState = state };
    }

    [Fact]
    public async Task A_switch_gives_the_open_sheet_the_new_source_and_a_late_push_of_the_old_one_changes_nothing()
    {
        var deviceId = Guid.NewGuid();
        var (lost, took) = (Guid.NewGuid(), Guid.NewGuid());
        var at = new DateTimeOffset(2026, 7, 24, 12, 0, 0, TimeSpan.Zero);
        var source = lost;
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(CreateReadingDeviceDetail(id) with
            {
                ActiveSourceId = source,
                CapturedAtUtc = source == lost ? at : at.AddHours(-2),
                Silent = source == took,
            }),
        };
        var updates = new FakeDeviceUpdatesClient();
        var sut = new DeviceDetailViewModel(
            apiClient, new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(apiClient),
            timeProvider: new MutableTimeProvider(at));
        await sut.LoadAsync(deviceId);

        source = took;
        updates.RaiseDeviceChanged(deviceId);
        updates.RaiseDeviceStateChanged(
            new DeviceStateChangedEvent(deviceId, null, at.AddHours(1), at.AddHours(1), "live") { DeviceSourceId = lost, Silent = false });

        sut.Device!.ActiveSourceId.Should().Be(took);
        sut.Device.CapturedAtUtc.Should().Be(at.AddHours(-2));
        sut.Header.Should().Be(DeviceSheetHeader.From(sut.Device, at, silent: true));
    }

    private static (DeviceDetailViewModel Sheet, FakeDeviceUpdatesClient Updates, List<TaskCompletionSource<TypedDeviceDetailResponse>> Reads)
        SheetOf(TypedDeviceDetailResponse loaded)
    {
        var reads = new List<TaskCompletionSource<TypedDeviceDetailResponse>>();
        var opened = false;
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (_, _) =>
            {
                if (!opened)
                {
                    opened = true;
                    return Task.FromResult(loaded);
                }

                var read = new TaskCompletionSource<TypedDeviceDetailResponse>();
                reads.Add(read);
                return read.Task;
            },
        };
        var updates = new FakeDeviceUpdatesClient();
        var sheet = new DeviceDetailViewModel(
            apiClient, new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(apiClient),
            timeProvider: new MutableTimeProvider(DateTimeOffset.UnixEpoch));
        return (sheet, updates, reads);
    }

    private static DeviceStateChangedEvent SpokenBy(Guid device, Guid source) =>
        new(device, null, DateTimeOffset.UnixEpoch.AddHours(1), DateTimeOffset.UnixEpoch.AddHours(1), "live") { DeviceSourceId = source };

    [Fact]
    public async Task A_push_of_a_source_the_sheet_does_not_know_reads_the_device_once_and_once_more_after()
    {
        var deviceId = Guid.NewGuid();
        var (lost, took) = (Guid.NewGuid(), Guid.NewGuid());
        var old = CreateReadingDeviceDetail(deviceId) with { ActiveSourceId = lost, CapturedAtUtc = DateTimeOffset.UnixEpoch };
        var (sheet, updates, reads) = SheetOf(old);
        await sheet.LoadAsync(deviceId);

        updates.RaiseDeviceStateChanged(SpokenBy(deviceId, took));
        updates.RaiseDeviceStateChanged(SpokenBy(deviceId, took));

        sheet.Device!.CapturedAtUtc.Should().Be(DateTimeOffset.UnixEpoch);
        reads.Should().ContainSingle();
        reads[0].SetResult(old);
        reads.Should().HaveCount(2);
        reads[1].SetResult(old with { ActiveSourceId = took });
        sheet.Device.ActiveSourceId.Should().Be(took);
        reads.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_push_after_a_failed_read_makes_the_sheet_read_again()
    {
        var deviceId = Guid.NewGuid();
        var (lost, took) = (Guid.NewGuid(), Guid.NewGuid());
        var old = CreateReadingDeviceDetail(deviceId) with { ActiveSourceId = lost };
        var time = new FakeTimeProvider();
        var reads = 0;
        var activity = new ActivitySignal();
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (_, _) =>
            {
                var number = Interlocked.Increment(ref reads);
                activity.Pulse();
                return number switch
                {
                    1 => Task.FromResult(old),
                    2 or 3 => Task.FromException<TypedDeviceDetailResponse>(new HttpRequestException("down")),
                    _ => Task.FromResult(old with { ActiveSourceId = took }),
                };
            },
        };
        var updates = new FakeDeviceUpdatesClient();
        var sheet = new DeviceDetailViewModel(
            apiClient, new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(apiClient),
            timeProvider: time);
        await sheet.LoadAsync(deviceId);
        sheet.PropertyChanged += (_, _) => activity.Pulse();
        updates.RaiseDeviceStateChanged(SpokenBy(deviceId, took));
        time.Advance(ChangedRead.RepeatAfter);
        await activity.UntilAsync(() => reads == 3);

        updates.RaiseDeviceStateChanged(SpokenBy(deviceId, took));

        await activity.UntilAsync(() => sheet.Device!.ActiveSourceId == took);
    }

    [Fact]
    public async Task A_sheet_without_an_active_source_reads_the_device_when_it_comes_back()
    {
        var deviceId = Guid.NewGuid();
        var only = Guid.NewGuid();
        var quiet = CreateReadingDeviceDetail(deviceId) with { ActiveSourceId = null, Availability = "Offline", CanonicalState = null };
        var (sheet, updates, reads) = SheetOf(quiet);
        await sheet.LoadAsync(deviceId);

        updates.RaiseDeviceAvailabilityChanged(new DeviceAvailabilityChangedEvent(deviceId, "Online", DateTimeOffset.UnixEpoch));
        reads.Should().ContainSingle();
        reads[0].SetResult(CreateReadingDeviceDetail(deviceId) with { ActiveSourceId = only });

        sheet.Device!.ActiveSourceId.Should().Be(only);
        sheet.Device.CanonicalState.Should().NotBeNull();
    }

    [Fact]
    public async Task A_push_taken_by_a_sheet_without_an_active_source_outlives_an_older_read()
    {
        var deviceId = Guid.NewGuid();
        var quiet = CreateReadingDeviceDetail(deviceId) with { ActiveSourceId = null };
        var (sheet, updates, reads) = SheetOf(quiet);
        await sheet.LoadAsync(deviceId);
        updates.RaiseDeviceChanged(deviceId);

        updates.RaiseDeviceStateChanged(SpokenBy(deviceId, Guid.NewGuid()));
        reads[0].SetResult(quiet with { ActiveSourceId = Guid.NewGuid(), CapturedAtUtc = DateTimeOffset.UnixEpoch });

        sheet.Device!.CapturedAtUtc.Should().Be(DateTimeOffset.UnixEpoch.AddHours(1));
    }

    [Fact]
    public async Task SheetKind_classifies_control_outlet_and_reading_devices()
    {
        var control = BuildSut(new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateDeviceDetail(id, canControl: true)),
        });
        await control.LoadAsync(Guid.NewGuid());
        control.SheetKind.Should().Be(DeviceSheetKind.Control);

        var outlet = BuildSut(new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateSwitchDeviceDetail(id, gangCount: 2, labels: ["Left", "Right"], onGangs: new HashSet<int> { 0, 1 })),
        });
        await outlet.LoadAsync(Guid.NewGuid());
        outlet.SheetKind.Should().Be(DeviceSheetKind.Outlet);

        var reading = BuildSut(new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(CreateReadingDeviceDetail(id)),
        });
        await reading.LoadAsync(Guid.NewGuid());
        reading.SheetKind.Should().Be(DeviceSheetKind.Reading);
    }

    private static TypedDeviceDetailResponse CreateCameraDeviceDetail(Guid id, IReadOnlyList<CapabilityAvailability>? capabilities = null)
    {
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Camera, capabilities ?? []);
        return TestData.CreateDeviceDetail(id, canControl: true) with
        {
            AvailabilityDescriptor = descriptor,
            CanonicalState = new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.OrdinalIgnoreCase),
        };
    }

    [Fact]
    public async Task A_camera_that_declares_no_capabilities_still_opens_the_camera_sheet()
    {
        var sut = BuildSut(new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(CreateCameraDeviceDetail(id)),
        });

        await sut.LoadAsync(Guid.NewGuid());

        sut.SheetKind.Should().Be(DeviceSheetKind.Camera);
    }

    [Fact]
    public async Task The_canonical_type_decides_the_camera_sheet_even_when_the_camera_has_controls()
    {
        var sut = BuildSut(new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(CreateCameraDeviceDetail(id,
            [
                new CapabilityAvailability("camera.pan", CapabilityKind.Number, Controllable: true, "Pan"),
                new CapabilityAvailability("camera.tilt", CapabilityKind.Number, Controllable: true, "Tilt"),
            ])),
        });

        await sut.LoadAsync(Guid.NewGuid());

        sut.SheetKind.Should().Be(DeviceSheetKind.Camera);
    }

    [Fact]
    public async Task The_camera_sheet_addresses_the_embedded_preview_for_the_device_it_loaded()
    {
        var deviceId = Guid.NewGuid();
        var sut = new DeviceDetailViewModel(
            new FakeReeveApiClient { DeviceHandler = (id, _) => Task.FromResult(CreateCameraDeviceDetail(id)) },
            new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(),
            new ViewModeService(new FakeReeveApiClient()),
            sessionManager: new FakeSessionManager { BaseUrl = "https://reeve.example" });

        await sut.LoadAsync(deviceId);

        sut.CameraEmbedUrl.Should().Be($"https://reeve.example/embed/camera/{deviceId:D}");
    }

    private static async Task<DeviceDetailViewModel> LoadedCameraAsync(string baseUrl = "https://reeve.example")
    {
        var sut = new DeviceDetailViewModel(
            new FakeReeveApiClient { DeviceHandler = (id, _) => Task.FromResult(CreateCameraDeviceDetail(id)) },
            new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(),
            new ViewModeService(new FakeReeveApiClient()),
            sessionManager: new FakeSessionManager { BaseUrl = baseUrl });
        await sut.LoadAsync(Guid.NewGuid());
        return sut;
    }

    [Fact]
    public async Task The_camera_picture_toggles_full_screen_and_offers_the_matching_label()
    {
        var sut = await LoadedCameraAsync();

        sut.ToggleCameraFullScreenCommand.Execute(null);
        sut.IsCameraFullScreen.Should().BeTrue();
        sut.CameraFullScreenLabel.Should().Be(BabyMonitorCopy.ExitFullScreen);

        sut.ToggleCameraFullScreenCommand.Execute(null);
        sut.IsCameraFullScreen.Should().BeFalse();
        sut.CameraFullScreenLabel.Should().Be(BabyMonitorCopy.EnterFullScreen);
    }

    [Fact]
    public async Task The_camera_sheet_scrolls_its_own_header_so_the_shell_pins_none_above_it()
    {
        var camera = await LoadedCameraAsync();
        var light = new DeviceDetailViewModel(
            new FakeReeveApiClient { DeviceHandler = (id, _) => Task.FromResult(TestData.CreateDeviceDetail(id, canControl: true)) },
            new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(),
            new ViewModeService(new FakeReeveApiClient()));
        await light.LoadAsync(Guid.NewGuid());

        camera.ShowsSharedHeader.Should().BeFalse();
        light.ShowsSharedHeader.Should().BeTrue("every other sheet keeps the header above its body");
        light.IsCameraFullScreen.Should().BeFalse();
    }

    [Fact]
    public async Task A_camera_with_no_address_cannot_go_full_screen()
    {
        var sut = await LoadedCameraAsync(baseUrl: "");

        sut.CanFullScreenCamera.Should().BeFalse();
        sut.ToggleCameraFullScreenCommand.Execute(null);

        sut.IsCameraFullScreen.Should().BeFalse();
    }

    [Fact]
    public async Task Losing_the_embed_address_leaves_camera_full_screen()
    {
        var isCamera = true;
        var sut = new DeviceDetailViewModel(
            new FakeReeveApiClient
            {
                DeviceHandler = (id, _) => Task.FromResult(isCamera
                    ? CreateCameraDeviceDetail(id)
                    : TestData.CreateDeviceDetail(id, canControl: true)),
            },
            new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(),
            new ViewModeService(new FakeReeveApiClient()),
            sessionManager: new FakeSessionManager { BaseUrl = "https://reeve.example" });
        await sut.LoadAsync(Guid.NewGuid());
        sut.ToggleCameraFullScreenCommand.Execute(null);
        sut.IsCameraFullScreen.Should().BeTrue();

        isCamera = false;
        await sut.LoadAsync(Guid.NewGuid());

        sut.CameraEmbedUrl.Should().BeNull();
        sut.IsCameraFullScreen.Should().BeFalse();
    }

    [Fact]
    public async Task Leaving_the_sheet_leaves_camera_full_screen()
    {
        var sut = await LoadedCameraAsync();
        sut.ToggleCameraFullScreenCommand.Execute(null);

        sut.Deactivate();

        sut.IsCameraFullScreen.Should().BeFalse();
    }

    [Fact]
    public async Task A_device_that_is_not_a_camera_carries_no_embed_address()
    {
        var sut = new DeviceDetailViewModel(
            new FakeReeveApiClient { DeviceHandler = (id, _) => Task.FromResult(TestData.CreateDeviceDetail(id, canControl: true)) },
            new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(),
            new ViewModeService(new FakeReeveApiClient()),
            sessionManager: new FakeSessionManager { BaseUrl = "https://reeve.example" });

        await sut.LoadAsync(Guid.NewGuid());

        sut.CameraEmbedUrl.Should().BeNull();
    }

    [Fact]
    public async Task VesselLevel_is_seeded_from_the_devices_current_brightness_on_load()
    {
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateDeviceDetail(id, canControl: true)),
        };
        var sut = BuildSut(apiClient);

        await sut.LoadAsync(Guid.NewGuid());

        sut.Level.Should().BeApproximately(0.40, 1e-9, "the vessel must reflect the device's current brightness (40/100), not open at 0");
    }

    [Fact]
    public async Task VesselLevel_tracks_a_live_value_only_brightness_push()
    {
        var deviceId = Guid.NewGuid();
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateDeviceDetail(id, canControl: true)),
        };
        var updates = new FakeDeviceUpdatesClient();
        var sut = new DeviceDetailViewModel(apiClient, new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(apiClient));
        await sut.LoadAsync(deviceId);
        sut.Level.Should().BeApproximately(0.40, 1e-9);

        var canonicalState = new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.OrdinalIgnoreCase)
        {
            ["light.isOn"] = new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: true),
            ["light.brightness"] = new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: 75),
        };
        updates.RaiseDeviceStateChanged(new DeviceStateChangedEvent(
            deviceId, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "live", CanonicalState: canonicalState));

        sut.Level.Should().BeApproximately(0.75, 1e-9, "a live value-only brightness push must move the vessel");
    }

    [Fact]
    public async Task VesselLevel_step_dispatches_the_mapped_canonical_value()
    {
        var commands = new List<DeviceCommand>();
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateDeviceDetail(id, canControl: true)),
            SendCanonicalCommandHandler = (id, command, _) =>
            {
                commands.Add(command);
                return Task.FromResult(new DeviceCommandResponse(Guid.NewGuid(), id, command.Values[0].Key, "Accepted", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            },
        };
        var sut = BuildSut(apiClient, new MutableTimeProvider(new DateTimeOffset(2026, 7, 23, 12, 0, 0, TimeSpan.Zero)));
        await sut.LoadAsync(Guid.NewGuid());

        await sut.SetLevelStepCommand.ExecuteAsync(new LevelStop(0.25, "25 %"));

        commands.Should().ContainSingle();
        var value = commands[0].Values.Should().ContainSingle().Subject;
        value.Key.Should().Be("light.brightness");
        value.Kind.Should().Be(CapabilityKind.Number);
        value.NumberValue.Should().Be(25);
    }

    [Fact]
    public async Task VesselLevel_continuous_drags_are_throttled_but_the_final_value_always_settles_on_release()
    {
        var numbers = new List<double?>();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 7, 23, 12, 0, 0, TimeSpan.Zero));
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateDeviceDetail(id, canControl: true)),
            SendCanonicalCommandHandler = (id, command, _) =>
            {
                numbers.Add(command.Values[0].NumberValue);
                return Task.FromResult(new DeviceCommandResponse(Guid.NewGuid(), id, command.Values[0].Key, "Accepted", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            },
        };
        var sut = BuildSut(apiClient, clock);
        await sut.LoadAsync(Guid.NewGuid());

        await sut.SetLevelContinuousCommand.ExecuteAsync(0.2);
        clock.Advance(TimeSpan.FromMilliseconds(30));
        await sut.SetLevelContinuousCommand.ExecuteAsync(0.4);
        clock.Advance(TimeSpan.FromMilliseconds(30));
        await sut.SetLevelContinuousCommand.ExecuteAsync(0.6);
        await sut.CommitLevelCommand.ExecuteAsync(null);

        numbers.Should().Equal(20, 60);
        numbers.Should().NotContain(40, "the intermediate drag inside the throttle window must be dropped");
    }

    [Fact]
    public async Task VesselLevel_continuous_drag_redispatches_once_the_throttle_window_elapses()
    {
        var numbers = new List<double?>();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 7, 23, 12, 0, 0, TimeSpan.Zero));
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateDeviceDetail(id, canControl: true)),
            SendCanonicalCommandHandler = (id, command, _) =>
            {
                numbers.Add(command.Values[0].NumberValue);
                return Task.FromResult(new DeviceCommandResponse(Guid.NewGuid(), id, command.Values[0].Key, "Accepted", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            },
        };
        var sut = BuildSut(apiClient, clock);
        await sut.LoadAsync(Guid.NewGuid());

        await sut.SetLevelContinuousCommand.ExecuteAsync(0.2);
        clock.Advance(TimeSpan.FromMilliseconds(120));
        await sut.SetLevelContinuousCommand.ExecuteAsync(0.4);

        numbers.Should().Equal(20, 40);
        numbers.Should().Contain(40, "the second drag lands after the throttle window elapsed, before any release");
    }

    [Fact]
    public async Task CriticalCapability_requires_a_second_confirming_tap_within_the_window()
    {
        var commands = new List<DeviceCommand>();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 7, 23, 12, 0, 0, TimeSpan.Zero));
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light,
        [
            new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, Controllable: true, "Power", IsCritical: true),
            new CapabilityAvailability("light.brightness", CapabilityKind.Number, Controllable: true, "Brightness", Unit: "percent", Min: 0, Max: 100),
        ]);
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateDeviceDetail(id, canControl: true) with { AvailabilityDescriptor = descriptor }),
            SendCanonicalCommandHandler = (id, command, _) =>
            {
                commands.Add(command);
                return Task.FromResult(new DeviceCommandResponse(Guid.NewGuid(), id, command.Values[0].Key, "Accepted", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            },
        };
        var sut = BuildSut(apiClient, clock);
        await sut.LoadAsync(Guid.NewGuid());

        await sut.PressCapabilityAsync("light.isOn", DeviceCommandValue.Toggle("light.isOn", true));
        sut.ShowConfirm.Should().BeTrue();
        commands.Should().BeEmpty();

        clock.Advance(TimeSpan.FromSeconds(2));
        await sut.PressCapabilityAsync("light.isOn", DeviceCommandValue.Toggle("light.isOn", true));
        sut.ShowConfirm.Should().BeFalse();
        commands.Should().ContainSingle();

        clock.Advance(TimeSpan.FromSeconds(6));
        await sut.PressCapabilityAsync("light.isOn", DeviceCommandValue.Toggle("light.isOn", true));
        sut.ShowConfirm.Should().BeTrue();
        commands.Should().ContainSingle("re-arming must not dispatch");

        await sut.PressCapabilityAsync("light.brightness", DeviceCommandValue.Number("light.brightness", 50));
        commands.Should().HaveCount(2);
        commands[1].Values[0].Key.Should().Be("light.brightness");
    }

    [Fact]
    public async Task CriticalVesselStep_arms_confirm_and_dispatches_only_on_the_confirming_second_step()
    {
        var commands = new List<DeviceCommand>();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 7, 23, 12, 0, 0, TimeSpan.Zero));
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light,
        [
            new CapabilityAvailability("light.brightness", CapabilityKind.Number, Controllable: true, "Brightness", Unit: "percent", Min: 0, Max: 100, IsCritical: true),
        ]);
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateDeviceDetail(id, canControl: true) with { AvailabilityDescriptor = descriptor }),
            SendCanonicalCommandHandler = (id, command, _) =>
            {
                commands.Add(command);
                return Task.FromResult(new DeviceCommandResponse(Guid.NewGuid(), id, command.Values[0].Key, "Accepted", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            },
        };
        var sut = BuildSut(apiClient, clock);
        await sut.LoadAsync(Guid.NewGuid());

        await sut.SetLevelStepCommand.ExecuteAsync(new LevelStop(0.25, "25 %"));
        sut.ShowConfirm.Should().BeTrue();
        commands.Should().BeEmpty("a critical vessel step must arm confirmation, not dispatch on the first tap");

        clock.Advance(TimeSpan.FromSeconds(2));
        await sut.SetLevelStepCommand.ExecuteAsync(new LevelStop(0.25, "25 %"));
        sut.ShowConfirm.Should().BeFalse();
        var value = commands.Should().ContainSingle().Subject.Values.Should().ContainSingle().Subject;
        value.Key.Should().Be("light.brightness");
        value.NumberValue.Should().Be(25);
    }

    [Fact]
    public async Task CriticalEnumOptionTap_arms_confirm_instead_of_dispatching_on_the_first_selection()
    {
        var commands = new List<DeviceCommand>();
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light,
        [
            new CapabilityAvailability("light.effect", CapabilityKind.Enum, Controllable: true, "Effect", AllowedTokens: ["calm", "party", "alarm"], IsCritical: true),
        ]);
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateDeviceDetail(id, canControl: true) with { AvailabilityDescriptor = descriptor }),
            SendCanonicalCommandHandler = (id, command, _) =>
            {
                commands.Add(command);
                return Task.FromResult(new DeviceCommandResponse(Guid.NewGuid(), id, command.Values[0].Key, "Accepted", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            },
        };
        var sut = BuildSut(apiClient, new MutableTimeProvider(new DateTimeOffset(2026, 7, 23, 12, 0, 0, TimeSpan.Zero)));
        await sut.LoadAsync(Guid.NewGuid());

        var enumRow = sut.ControlRows.OfType<EnumControlRow>().Single();

        enumRow.SelectedOption = enumRow.Options.Single(option => option.Token == "alarm");
        sut.ShowConfirm.Should().BeTrue();
        commands.Should().BeEmpty("a critical enum option-tap must route through the confirm gate, not dispatch directly");

        enumRow.SelectedOption = enumRow.Options.Single(option => option.Token == "party");
        sut.ShowConfirm.Should().BeTrue();
        commands.Should().BeEmpty();

        await sut.PressCapabilityAsync("light.effect", DeviceCommandValue.Enum("light.effect", "party"));
        sut.ShowConfirm.Should().BeFalse();
        commands.Should().ContainSingle().Which.Values[0].TokenValue.Should().Be("party");
    }

    [Fact]
    public async Task CriticalChannelGangToggle_arms_confirm_instead_of_dispatching_on_the_first_tap()
    {
        var commands = new List<DeviceCommand>();
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Switch,
        [
            new CapabilityAvailability("switch.channels", CapabilityKind.Channel, Controllable: true, "Channels",
                ChannelLabels: [new ChannelLabel(0, "Left"), new ChannelLabel(1, "Right")], IsCritical: true),
        ]);
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(
                TestData.CreateSwitchDeviceDetail(id, gangCount: 2, labels: ["Left", "Right"], onGangs: new HashSet<int>())
                with { AvailabilityDescriptor = descriptor }),
            SendCanonicalCommandHandler = (id, command, _) =>
            {
                commands.Add(command);
                return Task.FromResult(new DeviceCommandResponse(Guid.NewGuid(), id, command.Values[0].Key, "Accepted", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            },
        };
        var sut = BuildSut(apiClient, new MutableTimeProvider(new DateTimeOffset(2026, 7, 23, 12, 0, 0, TimeSpan.Zero)));
        await sut.LoadAsync(Guid.NewGuid());

        var gang = sut.ControlRows.OfType<ChannelControlRow>().Single().Gangs[1];

        gang.IsOn = true;
        sut.ShowConfirm.Should().BeTrue();
        commands.Should().BeEmpty("a critical channel gang toggle must route through the confirm gate, not dispatch directly");
    }

    [Fact]
    public async Task Confirm_affordance_auto_expires_when_the_window_lapses_without_a_confirming_tap()
    {
        var commands = new List<DeviceCommand>();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 7, 23, 12, 0, 0, TimeSpan.Zero));
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light,
        [
            new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, Controllable: true, "Power", IsCritical: true),
        ]);
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateDeviceDetail(id, canControl: true) with { AvailabilityDescriptor = descriptor }),
            SendCanonicalCommandHandler = (id, command, _) =>
            {
                commands.Add(command);
                return Task.FromResult(new DeviceCommandResponse(Guid.NewGuid(), id, command.Values[0].Key, "Accepted", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            },
        };
        var sut = BuildSut(apiClient, clock);
        await sut.LoadAsync(Guid.NewGuid());

        await sut.PressCapabilityAsync("light.isOn", DeviceCommandValue.Toggle("light.isOn", true));
        sut.ShowConfirm.Should().BeTrue();
        sut.PendingConfirmKey.Should().Be("light.isOn");

        clock.Advance(CriticalConfirmationState.DefaultConfirmWindow + TimeSpan.FromSeconds(1));
        sut.ShowConfirm.Should().BeFalse("the confirm affordance must visibly expire once the window lapses");
        sut.PendingConfirmKey.Should().BeNull();
        commands.Should().BeEmpty("an expiry is not a dispatch");

        await sut.PressCapabilityAsync("light.isOn", DeviceCommandValue.Toggle("light.isOn", true));
        sut.ShowConfirm.Should().BeTrue("a tap after expiry arms a fresh confirmation");
        commands.Should().BeEmpty("re-arming after expiry must not dispatch");

        clock.Advance(CriticalConfirmationState.DefaultConfirmWindow + TimeSpan.FromSeconds(1));
        sut.ShowConfirm.Should().BeFalse();
    }

    [Fact]
    public async Task CriticalChannelCapability_arms_confirmation_for_a_gang_toggle_before_dispatch()
    {
        var commands = new List<DeviceCommand>();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 7, 23, 12, 0, 0, TimeSpan.Zero));
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Switch,
        [
            new CapabilityAvailability("switch.channels", CapabilityKind.Channel, Controllable: true, "Channels",
                ChannelLabels: [new ChannelLabel(0, "Left"), new ChannelLabel(1, "Right")], IsCritical: true),
        ]);
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(
                TestData.CreateSwitchDeviceDetail(id, gangCount: 2, labels: ["Left", "Right"], onGangs: new HashSet<int> { 0, 1 })
                    with { AvailabilityDescriptor = descriptor }),
            SendCanonicalCommandHandler = (id, command, _) =>
            {
                commands.Add(command);
                return Task.FromResult(new DeviceCommandResponse(Guid.NewGuid(), id, command.Values[0].Key, "Accepted", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            },
        };
        var sut = BuildSut(apiClient, clock);
        await sut.LoadAsync(Guid.NewGuid());

        await sut.PressCapabilityAsync("switch.channels[0].isOn", DeviceCommandValue.Toggle("switch.channels[0].isOn", false));
        sut.ShowConfirm.Should().BeTrue("a gang of a critical Channel capability must require a confirming second tap");
        sut.PendingConfirmKey.Should().Be("switch.channels[0].isOn");
        commands.Should().BeEmpty("the critical socket must not switch on a single tap");

        clock.Advance(TimeSpan.FromSeconds(2));
        await sut.PressCapabilityAsync("switch.channels[0].isOn", DeviceCommandValue.Toggle("switch.channels[0].isOn", false));
        sut.ShowConfirm.Should().BeFalse();
        commands.Should().ContainSingle();
        commands[0].Values[0].Key.Should().Be("switch.channels[0].isOn");
    }

    [Fact]
    public async Task NonCriticalChannel_gang_toggle_dispatches_on_the_first_tap()
    {
        var commands = new List<DeviceCommand>();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 7, 23, 12, 0, 0, TimeSpan.Zero));
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateSwitchDeviceDetail(
                id, gangCount: 2, labels: ["Left", "Right"], onGangs: new HashSet<int> { 0, 1 })),
            SendCanonicalCommandHandler = (id, command, _) =>
            {
                commands.Add(command);
                return Task.FromResult(new DeviceCommandResponse(Guid.NewGuid(), id, command.Values[0].Key, "Accepted", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            },
        };
        var sut = BuildSut(apiClient, clock);
        await sut.LoadAsync(Guid.NewGuid());

        await sut.PressCapabilityAsync("switch.channels[0].isOn", DeviceCommandValue.Toggle("switch.channels[0].isOn", false));
        sut.ShowConfirm.Should().BeFalse("a non-critical gang must not arm confirmation");
        commands.Should().ContainSingle();
        commands[0].Values[0].Key.Should().Be("switch.channels[0].isOn");
    }

    [Fact]
    public async Task CriticalEnumCapability_arms_confirmation_before_dispatch()
    {
        var commands = new List<DeviceCommand>();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 7, 23, 12, 0, 0, TimeSpan.Zero));
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light,
        [
            new CapabilityAvailability("light.effect", CapabilityKind.Enum, Controllable: true, "Effect",
                AllowedTokens: ["none", "strobe", "candle"], IsCritical: true),
        ]);
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateDeviceDetail(id, canControl: true) with { AvailabilityDescriptor = descriptor }),
            SendCanonicalCommandHandler = (id, command, _) =>
            {
                commands.Add(command);
                return Task.FromResult(new DeviceCommandResponse(Guid.NewGuid(), id, command.Values[0].Key, "Accepted", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            },
        };
        var sut = BuildSut(apiClient, clock);
        await sut.LoadAsync(Guid.NewGuid());

        await sut.PressCapabilityAsync("light.effect", DeviceCommandValue.Enum("light.effect", "strobe"));
        sut.ShowConfirm.Should().BeTrue("a critical enum selection must require a confirming second tap");
        commands.Should().BeEmpty();

        clock.Advance(TimeSpan.FromSeconds(2));
        await sut.PressCapabilityAsync("light.effect", DeviceCommandValue.Enum("light.effect", "strobe"));
        sut.ShowConfirm.Should().BeFalse();
        commands.Should().ContainSingle();
        commands[0].Values[0].Key.Should().Be("light.effect");
    }

    [Fact]
    public async Task CriticalEnum_press_on_another_token_arms_that_token_and_never_sends_the_first()
    {
        var commands = new List<DeviceCommand>();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 7, 24, 12, 0, 0, TimeSpan.Zero));
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light,
        [
            new CapabilityAvailability("alarm.mode", CapabilityKind.Enum, Controllable: true, "Alarm",
                AllowedTokens: ["calm", "alarm", "test"], IsCritical: true),
        ]);
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateDeviceDetail(id, canControl: true) with { AvailabilityDescriptor = descriptor }),
            SendCanonicalCommandHandler = (id, command, _) =>
            {
                commands.Add(command);
                return Task.FromResult(new DeviceCommandResponse(Guid.NewGuid(), id, command.Values[0].Key, "Accepted", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            },
        };
        var sut = BuildSut(apiClient, clock);
        await sut.LoadAsync(Guid.NewGuid());

        await sut.PressCapabilityAsync("alarm.mode", DeviceCommandValue.Enum("alarm.mode", "alarm"));
        sut.ShowConfirm.Should().BeTrue();
        sut.PendingConfirmKey.Should().Be("alarm.mode");
        commands.Should().BeEmpty();

        clock.Advance(TimeSpan.FromSeconds(1));
        await sut.PressCapabilityAsync("alarm.mode", DeviceCommandValue.Enum("alarm.mode", "calm"));
        sut.ShowConfirm.Should().BeTrue();
        commands.Should().BeEmpty();

        await sut.PressCapabilityAsync("alarm.mode", DeviceCommandValue.Enum("alarm.mode", "calm"));

        sut.ShowConfirm.Should().BeFalse();
        var value = commands.Should().ContainSingle().Subject.Values.Should().ContainSingle().Subject;
        value.Key.Should().Be("alarm.mode");
        value.TokenValue.Should().Be("calm");
    }

    [Fact]
    public async Task CriticalEnum_confirm_dispatches_the_armed_token_from_the_pill()
    {
        var commands = new List<DeviceCommand>();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 7, 24, 12, 0, 0, TimeSpan.Zero));
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light,
        [
            new CapabilityAvailability("alarm.mode", CapabilityKind.Enum, Controllable: true, "Alarm",
                AllowedTokens: ["calm", "alarm", "test"], IsCritical: true),
        ]);
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateDeviceDetail(id, canControl: true) with { AvailabilityDescriptor = descriptor }),
            SendCanonicalCommandHandler = (id, command, _) =>
            {
                commands.Add(command);
                return Task.FromResult(new DeviceCommandResponse(Guid.NewGuid(), id, command.Values[0].Key, "Accepted", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            },
        };
        var sut = BuildSut(apiClient, clock);
        await sut.LoadAsync(Guid.NewGuid());

        await sut.PressCapabilityAsync("alarm.mode", DeviceCommandValue.Enum("alarm.mode", "alarm"));
        sut.ShowConfirm.Should().BeTrue();
        commands.Should().BeEmpty();

        clock.Advance(TimeSpan.FromSeconds(1));
        await sut.ConfirmPendingAsync();

        sut.ShowConfirm.Should().BeFalse();
        var value = commands.Should().ContainSingle().Subject.Values.Should().ContainSingle().Subject;
        value.Key.Should().Be("alarm.mode");
        value.TokenValue.Should().Be("alarm", "the armed token must dispatch even when the confirming press forwards no usable value");
    }

    [Fact]
    public async Task Arming_one_critical_capability_does_not_let_a_second_critical_capability_dispatch_on_its_first_tap()
    {
        var commands = new List<DeviceCommand>();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 7, 24, 12, 0, 0, TimeSpan.Zero));
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Switch,
        [
            new CapabilityAvailability("switch.channels", CapabilityKind.Channel, Controllable: true, "Channels",
                ChannelLabels: [new ChannelLabel(0, "Left"), new ChannelLabel(1, "Right")], IsCritical: true),
        ]);
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(
                TestData.CreateSwitchDeviceDetail(id, gangCount: 2, labels: ["Left", "Right"], onGangs: new HashSet<int> { 0, 1 })
                    with { AvailabilityDescriptor = descriptor }),
            SendCanonicalCommandHandler = (id, command, _) =>
            {
                commands.Add(command);
                return Task.FromResult(new DeviceCommandResponse(Guid.NewGuid(), id, command.Values[0].Key, "Accepted", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            },
        };
        var sut = BuildSut(apiClient, clock);
        await sut.LoadAsync(Guid.NewGuid());

        await sut.PressCapabilityAsync("switch.channels[0].isOn", DeviceCommandValue.Toggle("switch.channels[0].isOn", false));
        sut.ShowConfirm.Should().BeTrue();
        sut.PendingConfirmKey.Should().Be("switch.channels[0].isOn");
        commands.Should().BeEmpty();

        clock.Advance(TimeSpan.FromSeconds(1));
        await sut.PressCapabilityAsync("switch.channels[1].isOn", DeviceCommandValue.Toggle("switch.channels[1].isOn", false));
        sut.ShowConfirm.Should().BeTrue("the second critical capability must arm its own confirmation");
        sut.PendingConfirmKey.Should().Be("switch.channels[1].isOn", "the armed key must switch to the newly pressed gang");
        commands.Should().BeEmpty("gang 1 must not dispatch on its first tap just because gang 0 was armed");

        clock.Advance(TimeSpan.FromSeconds(1));
        await sut.PressCapabilityAsync("switch.channels[1].isOn", DeviceCommandValue.Toggle("switch.channels[1].isOn", false));
        sut.ShowConfirm.Should().BeFalse();
        commands.Should().ContainSingle();
        commands[0].Values[0].Key.Should().Be("switch.channels[1].isOn");
    }

    [Fact]
    public async Task CommitLevel_of_a_critical_number_arms_confirm_and_dispatches_only_on_the_second_commit()
    {
        var commands = new List<DeviceCommand>();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 7, 24, 12, 0, 0, TimeSpan.Zero));
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Cover,
        [
            new CapabilityAvailability("cover.position", CapabilityKind.Number, Controllable: true, "Position",
                Unit: "percent", Min: 0, Max: 100, IsCritical: true),
        ]);
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateDeviceDetail(id, canControl: true) with { AvailabilityDescriptor = descriptor }),
            SendCanonicalCommandHandler = (id, command, _) =>
            {
                commands.Add(command);
                return Task.FromResult(new DeviceCommandResponse(Guid.NewGuid(), id, command.Values[0].Key, "Accepted", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            },
        };
        var sut = BuildSut(apiClient, clock);
        await sut.LoadAsync(Guid.NewGuid());

        sut.Level = 0.5;
        await sut.CommitLevelCommand.ExecuteAsync(null);
        sut.ShowConfirm.Should().BeTrue("a critical vessel commit must arm Confirm? on release");
        sut.PendingConfirmKey.Should().Be("cover.position");
        commands.Should().BeEmpty("a critical vessel must not actuate on the first release");

        clock.Advance(TimeSpan.FromSeconds(1));
        sut.Level = 0.5;
        await sut.CommitLevelCommand.ExecuteAsync(null);
        sut.ShowConfirm.Should().BeFalse();
        var value = commands.Should().ContainSingle().Subject.Values.Should().ContainSingle().Subject;
        value.Key.Should().Be("cover.position");
        value.NumberValue.Should().Be(50);
    }

    [Fact]
    public async Task Descriptor_rebuild_mid_drag_does_not_snap_the_vessel_level_away_from_the_users_value()
    {
        var deviceId = Guid.NewGuid();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 7, 24, 12, 0, 0, TimeSpan.Zero));
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateDeviceDetail(id, canControl: true)),
            SendCanonicalCommandHandler = (id, command, _) =>
                Task.FromResult(new DeviceCommandResponse(Guid.NewGuid(), id, command.Values[0].Key, "Accepted", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)),
        };
        var updates = new FakeDeviceUpdatesClient();
        var sut = new DeviceDetailViewModel(apiClient, new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(apiClient), timeProvider: clock);
        await sut.LoadAsync(deviceId);
        sut.Level.Should().BeApproximately(0.40, 1e-9);

        await sut.SetLevelContinuousCommand.ExecuteAsync(0.90);
        sut.Level.Should().BeApproximately(0.90, 1e-9);

        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light,
        [
            new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, Controllable: true, "Power"),
            new CapabilityAvailability("light.brightness", CapabilityKind.Number, Controllable: true, "Brightness", Unit: "percent", Min: 0, Max: 100),
        ]);
        var canonicalState = new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.OrdinalIgnoreCase)
        {
            ["light.isOn"] = new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: true),
            ["light.brightness"] = new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: 10),
        };
        updates.Redefine(apiClient, sut.Device! with { AvailabilityDescriptor = descriptor });
        updates.RaiseDeviceStateChanged(new DeviceStateChangedEvent(
            deviceId, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "live", CanonicalState: canonicalState));

        sut.Level.Should().BeApproximately(0.90, 1e-9, "a descriptor rebuild mid-drag must not fight the user's in-flight vessel value");
    }

    [Fact]
    public async Task Critical_vessel_drag_marks_the_guard_in_flight_so_a_value_only_echo_does_not_snap_the_preview()
    {
        var deviceId = Guid.NewGuid();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 7, 24, 12, 0, 0, TimeSpan.Zero));
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Cover,
        [
            new CapabilityAvailability("cover.position", CapabilityKind.Number, Controllable: true, "Position",
                Unit: "percent", Min: 0, Max: 100, IsCritical: true),
        ]);
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateDeviceDetail(id, canControl: true) with { AvailabilityDescriptor = descriptor }),
            SendCanonicalCommandHandler = (id, command, _) =>
                Task.FromResult(new DeviceCommandResponse(Guid.NewGuid(), id, command.Values[0].Key, "Accepted", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)),
        };
        var updates = new FakeDeviceUpdatesClient();
        var sut = new DeviceDetailViewModel(apiClient, new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(apiClient), timeProvider: clock);
        await sut.LoadAsync(deviceId);

        await sut.SetLevelContinuousCommand.ExecuteAsync(0.90);
        sut.Level.Should().BeApproximately(0.90, 1e-9);

        var canonicalState = new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.OrdinalIgnoreCase)
        {
            ["cover.position"] = new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: 10),
        };
        updates.RaiseDeviceStateChanged(new DeviceStateChangedEvent(
            deviceId, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "live", CanonicalState: canonicalState));

        sut.Level.Should().BeApproximately(0.90, 1e-9, "a value-only echo mid-drag must not fight a critical vessel's in-flight value");
    }

    [Fact]
    public async Task Descriptor_rebuild_that_turns_the_vessel_critical_refreshes_the_cached_gate_and_withholds_drags()
    {
        var deviceId = Guid.NewGuid();
        var numbers = new List<double?>();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 7, 24, 12, 0, 0, TimeSpan.Zero));
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateDeviceDetail(id, canControl: true)),
            SendCanonicalCommandHandler = (id, command, _) =>
            {
                numbers.Add(command.Values[0].NumberValue);
                return Task.FromResult(new DeviceCommandResponse(Guid.NewGuid(), id, command.Values[0].Key, "Accepted", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            },
        };
        var updates = new FakeDeviceUpdatesClient();
        var sut = new DeviceDetailViewModel(apiClient, new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(apiClient), timeProvider: clock);
        await sut.LoadAsync(deviceId);

        await sut.SetLevelContinuousCommand.ExecuteAsync(0.20);
        numbers.Should().Equal(new double?[] { 20 }, "a non-critical vessel streams intermediate drags");

        var criticalDescriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light,
        [
            new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, Controllable: true, "Power"),
            new CapabilityAvailability("light.brightness", CapabilityKind.Number, Controllable: true, "Brightness", Unit: "percent", Min: 0, Max: 100, IsCritical: true),
        ]);
        updates.Redefine(apiClient, sut.Device! with { AvailabilityDescriptor = criticalDescriptor });

        clock.Advance(TimeSpan.FromMilliseconds(200));
        await sut.SetLevelContinuousCommand.ExecuteAsync(0.60);

        sut.Level.Should().BeApproximately(0.60, 1e-9, "the preview still tracks the drag");
        numbers.Should().Equal(new double?[] { 20 }, "once the vessel is critical the continuous drag is withheld — no new streamed dispatch");
    }

    [Fact]
    public async Task ResetConfirm_disarms_clears_state_and_cancels_the_pending_expiry_timer()
    {
        var commands = new List<DeviceCommand>();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 7, 24, 12, 0, 0, TimeSpan.Zero));
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light,
        [
            new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, Controllable: true, "Power", IsCritical: true),
        ]);
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateDeviceDetail(id, canControl: true) with { AvailabilityDescriptor = descriptor }),
            SendCanonicalCommandHandler = (id, command, _) =>
            {
                commands.Add(command);
                return Task.FromResult(new DeviceCommandResponse(Guid.NewGuid(), id, command.Values[0].Key, "Accepted", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            },
        };
        var sut = BuildSut(apiClient, clock);
        await sut.LoadAsync(Guid.NewGuid());

        await sut.PressCapabilityAsync("light.isOn", DeviceCommandValue.Toggle("light.isOn", true));
        sut.ShowConfirm.Should().BeTrue();
        sut.PendingConfirmKey.Should().Be("light.isOn");
        clock.ActiveTimerCount.Should().Be(1, "arming a critical capability schedules a pending expiry timer");

        sut.ResetConfirm();
        sut.ShowConfirm.Should().BeFalse("dismiss disarms the confirm affordance");
        sut.PendingConfirmKey.Should().BeNull();
        clock.ActiveTimerCount.Should().Be(0, "dismiss must cancel (dispose) the pending expiry timer, not leak it");

        clock.Advance(CriticalConfirmationState.DefaultConfirmWindow + TimeSpan.FromSeconds(1));
        sut.ShowConfirm.Should().BeFalse("a cancelled expiry timer must not re-fire");
        commands.Should().BeEmpty("dismiss is not a dispatch");
    }

    [Fact]
    public async Task TurnAllOff_refreshes_history_once_not_once_per_gang()
    {
        var commands = new List<DeviceCommand>();
        var historyCalls = 0;
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateSwitchDeviceDetail(id, gangCount: 3, labels: ["A", "B", "C"], onGangs: new HashSet<int> { 0, 1, 2 })),
            HistoryHandler = (id, _, _) =>
            {
                historyCalls++;
                return Task.FromResult(TestData.CreateHistory(id));
            },
            SendCanonicalCommandHandler = (id, command, _) =>
            {
                commands.Add(command);
                return Task.FromResult(new DeviceCommandResponse(Guid.NewGuid(), id, command.Values[0].Key, "Accepted", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            },
        };
        var sut = BuildSut(apiClient);
        await sut.LoadAsync(Guid.NewGuid());

        historyCalls = 0;
        await sut.TurnAllOffCommand.ExecuteAsync(null);

        commands.Should().HaveCount(3, "each on-gang is still dispatched");
        commands.Select(command => command.Values[0].Key)
            .Should().BeEquivalentTo("switch.channels[0].isOn", "switch.channels[1].isOn", "switch.channels[2].isOn");
        historyCalls.Should().Be(1, "the bulk action refreshes history exactly once, not once per gang");
    }

    [Fact]
    public async Task Selecting_7d_calls_the_spanning_analytics_series_and_24h_calls_the_raw_ranged_history()
    {
        var now = new DateTimeOffset(2026, 7, 23, 12, 0, 0, TimeSpan.Zero);
        var api = new RangeRecordingApiClient();
        var sut = new DeviceDetailViewModel(api, new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(api), timeProvider: new MutableTimeProvider(now));
        await sut.LoadAsync(Guid.NewGuid());

        await sut.SelectSegmentCommand.ExecuteAsync(HistorySegment.Last7Days);
        api.ChartFrom.Should().Be(now - TimeSpan.FromDays(7));
        api.ChartTo.Should().Be(now);
        api.ChartCalls.Should().Be(1);

        await sut.SelectSegmentCommand.ExecuteAsync(HistorySegment.Last24Hours);
        api.HistoryFrom.Should().Be(now - TimeSpan.FromHours(24));
        api.HistoryTo.Should().Be(now);
    }

    [Fact]
    public async Task Favourite_add_and_remove_flip_IsFavourite_from_the_service_result()
    {
        var deviceId = Guid.NewGuid();
        var favourites = new RecordingFavouritesService();
        var sut = BuildSut(new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateDeviceDetail(id, canControl: true)),
        }, favourites: favourites);
        await sut.LoadAsync(deviceId);

        sut.IsFavourite.Should().BeFalse();

        await sut.AddFavouriteCommand.ExecuteAsync(null);
        favourites.AddCalls.Should().Be(1);
        sut.IsFavourite.Should().BeTrue();

        await sut.RemoveFavouriteCommand.ExecuteAsync(null);
        favourites.RemoveCalls.Should().Be(1);
        sut.IsFavourite.Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Favourite_change_on_an_older_server_keeps_the_star_and_says_the_server_is_too_old(bool starred)
    {
        var deviceId = Guid.NewGuid();
        var notices = new FavouriteNotices();
        var api = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateDeviceDetail(id, canControl: true)),
            MyPreferencesHandler = _ => Task.FromResult(new UserPreferencesResponse(starred ? [deviceId] : [], new Dictionary<string, object?>())),
            AddFavouriteHandler = (_, _) => throw new ApiException(404, "Not Found"),
            RemoveFavouriteHandler = (_, _) => throw new ApiException(404, "Not Found"),
        };
        var sut = BuildSut(api, favourites: new FavouritesService(api), notices: notices);
        await sut.LoadAsync(deviceId);

        await sut.ToggleFavouriteCommand.ExecuteAsync(null);

        sut.IsFavourite.Should().Be(starred);
        notices.Posted.Should().ContainSingle().Which.Should().Contain("too old").And.Contain("Update the server");
    }

    [Fact]
    public async Task Favourite_change_that_does_not_reach_the_server_keeps_the_star_and_says_so()
    {
        var notices = new FavouriteNotices();
        var api = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateDeviceDetail(id, canControl: true)),
            AddFavouriteHandler = (_, _) => throw new HttpRequestException("no route to reeve.internal"),
        };
        var sut = BuildSut(api, favourites: new FavouritesService(api), notices: notices);
        await sut.LoadAsync(Guid.NewGuid());

        await sut.AddFavouriteCommand.ExecuteAsync(null);

        sut.IsFavourite.Should().BeFalse();
        notices.Posted.Should().Equal("The request did not get through. Try again.");
    }

    private sealed class FavouriteNotices : IAppNotices
    {
        public List<string> Posted { get; } = [];

        public void Post(string message) => Posted.Add(message);
    }

    [Fact]
    public async Task Favourite_commands_are_inert_when_no_service_is_wired()
    {
        var sut = BuildSut(new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateDeviceDetail(id, canControl: true)),
        });
        await sut.LoadAsync(Guid.NewGuid());

        var act = async () => await sut.AddFavouriteCommand.ExecuteAsync(null);
        await act.Should().NotThrowAsync();
        sut.IsFavourite.Should().BeFalse();
    }

    [Fact]
    public async Task TurnAllOff_turns_every_on_gang_off_and_shows_the_change_strip_with_the_toggled_count()
    {
        var commands = new List<DeviceCommand>();
        var strip = new RecordingChangeStripPresenter();
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateSwitchDeviceDetail(id, gangCount: 2, labels: ["Left", "Right"], onGangs: new HashSet<int> { 0, 1 })),
            SendCanonicalCommandHandler = (id, command, _) =>
            {
                commands.Add(command);
                return Task.FromResult(new DeviceCommandResponse(Guid.NewGuid(), id, command.Values[0].Key, "Accepted", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            },
        };
        var sut = BuildSut(apiClient, changeStrip: strip);
        await sut.LoadAsync(Guid.NewGuid());

        await sut.TurnAllOffCommand.ExecuteAsync(null);

        commands.Should().HaveCount(2);
        commands.Should().NotBeEmpty().And.OnlyContain(command => command.Values[0].BoolValue == false);
        commands.Select(command => command.Values[0].Key).Should().BeEquivalentTo("switch.channels[0].isOn", "switch.channels[1].isOn");
        strip.Shown.Should().ContainSingle();
        strip.Shown[0].Message.Should().Contain("Turn both off").And.Contain("2 things changed");
    }

    [Fact]
    public async Task TurnAllOff_still_turns_gangs_off_with_no_change_strip_presenter()
    {
        var commands = new List<DeviceCommand>();
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateSwitchDeviceDetail(id, gangCount: 2, labels: ["Left", "Right"], onGangs: new HashSet<int> { 0, 1 })),
            SendCanonicalCommandHandler = (id, command, _) =>
            {
                commands.Add(command);
                return Task.FromResult(new DeviceCommandResponse(Guid.NewGuid(), id, command.Values[0].Key, "Accepted", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            },
        };
        var sut = BuildSut(apiClient);
        await sut.LoadAsync(Guid.NewGuid());

        var act = async () => await sut.TurnAllOffCommand.ExecuteAsync(null);
        await act.Should().NotThrowAsync();
        commands.Should().HaveCount(2);
    }

    [Fact]
    public async Task TurnAllOff_skips_already_off_gangs_and_counts_only_the_ones_it_toggled()
    {
        var commands = new List<DeviceCommand>();
        var strip = new RecordingChangeStripPresenter();
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateSwitchDeviceDetail(id, gangCount: 2, labels: ["Left", "Right"], onGangs: new HashSet<int> { 0 })),
            SendCanonicalCommandHandler = (id, command, _) =>
            {
                commands.Add(command);
                return Task.FromResult(new DeviceCommandResponse(Guid.NewGuid(), id, command.Values[0].Key, "Accepted", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            },
        };
        var sut = BuildSut(apiClient, changeStrip: strip);
        await sut.LoadAsync(Guid.NewGuid());

        await sut.TurnAllOffCommand.ExecuteAsync(null);

        commands.Should().ContainSingle();
        commands[0].Values[0].Key.Should().Be("switch.channels[0].isOn");
        commands[0].Values[0].BoolValue.Should().Be(false);
        commands.Select(command => command.Values[0].Key).Should().NotContain("switch.channels[1].isOn",
            "an already-off gang must not receive a redundant Toggle(false)");

        strip.Shown.Should().ContainSingle();
        strip.Shown[0].Message.Should().Contain("Turn off").And.Contain("1 thing changed");
        strip.Shown[0].Message.Should().NotContain("things changed",
            "one toggled gang degrades to the singular \"1 thing changed\", never the total gang count");
    }

    [Fact]
    public async Task MoveToRoom_only_raises_the_trigger_and_never_writes_the_assignment()
    {
        var assignmentCalls = 0;
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateDeviceDetail(id, canControl: true)),
            UpdateDeviceAssignmentHandler = (_, _, _) =>
            {
                assignmentCalls++;
                throw new InvalidOperationException("this view model must not write the assignment — that is MoveToRoomViewModel's job.");
            },
        };
        var sut = BuildSut(apiClient);
        await sut.LoadAsync(Guid.NewGuid());

        var raised = false;
        sut.MoveToRoomRequested += () => raised = true;

        sut.MoveToRoomCommand.Execute(null);

        raised.Should().BeTrue();
        assignmentCalls.Should().Be(0);
    }

    [Fact]
    public async Task Segment_fetch_failures_are_offline_safe_and_never_throw()
    {
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateDeviceDetail(id, canControl: true)),
        };
        var sut = BuildSut(apiClient, new MutableTimeProvider(new DateTimeOffset(2026, 7, 23, 12, 0, 0, TimeSpan.Zero)));
        await sut.LoadAsync(Guid.NewGuid());

        var lastSeries = sut.ChartSeries;
        apiClient.ChartSeriesHandler = (_, _, _, _, _) => throw new InvalidOperationException("offline");
        apiClient.HistoryHandler = (_, _, _) => throw new InvalidOperationException("offline");

        var seven = async () => await sut.SelectSegmentCommand.ExecuteAsync(HistorySegment.Last7Days);
        await seven.Should().NotThrowAsync();
        sut.ChartSeries.Should().BeSameAs(lastSeries, "a failed fetch keeps the last series rather than throwing");

        var day = async () => await sut.SelectSegmentCommand.ExecuteAsync(HistorySegment.Last24Hours);
        await day.Should().NotThrowAsync();
        sut.ChartSeries.Should().BeSameAs(lastSeries);
    }

    [Fact]
    public async Task Confirm_expiry_is_marshalled_onto_the_main_thread_before_mutating_bound_state()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 7, 24, 12, 0, 0, TimeSpan.Zero));
        var dispatcher = new FakeMainThreadDispatcher { Defer = true };
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light,
        [
            new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, Controllable: true, "Power", IsCritical: true),
        ]);
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateDeviceDetail(id, canControl: true) with { AvailabilityDescriptor = descriptor }),
        };
        var sut = new DeviceDetailViewModel(apiClient, new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(),
            new ViewModeService(apiClient),
            timeProvider: clock, mainThreadDispatcher: dispatcher);
        await sut.LoadAsync(Guid.NewGuid());

        await sut.PressCapabilityAsync("light.isOn", DeviceCommandValue.Toggle("light.isOn", true));
        sut.ShowConfirm.Should().BeTrue();
        var postsBeforeExpiry = dispatcher.PostCount;

        clock.Advance(CriticalConfirmationState.DefaultConfirmWindow + TimeSpan.FromSeconds(1));
        dispatcher.PostCount.Should().Be(postsBeforeExpiry + 1, "the expiry callback must be marshalled through the dispatcher, not run inline");
        sut.ShowConfirm.Should().BeTrue("the off-thread timer must NOT mutate bound state before it reaches the UI thread");

        dispatcher.DrainPending();
        sut.ShowConfirm.Should().BeFalse("once marshalled onto the UI thread the affordance expires");
        sut.PendingConfirmKey.Should().BeNull();
    }

    [Fact]
    public async Task Stale_expiry_timer_callback_does_not_clobber_a_freshly_rearmed_confirmation()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 7, 24, 12, 0, 0, TimeSpan.Zero));
        var dispatcher = new FakeMainThreadDispatcher { Defer = true };
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light,
        [
            new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, Controllable: true, "Power", IsCritical: true),
            new CapabilityAvailability("fan.isOn", CapabilityKind.Toggle, Controllable: true, "Fan", IsCritical: true),
        ]);
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateDeviceDetail(id, canControl: true) with { AvailabilityDescriptor = descriptor }),
        };
        var sut = new DeviceDetailViewModel(apiClient, new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(),
            new ViewModeService(apiClient),
            timeProvider: clock, mainThreadDispatcher: dispatcher);
        await sut.LoadAsync(Guid.NewGuid());

        await sut.PressCapabilityAsync("light.isOn", DeviceCommandValue.Toggle("light.isOn", true));
        sut.ShowConfirm.Should().BeTrue();
        sut.PendingConfirmKey.Should().Be("light.isOn");

        var postsBeforeExpiry = dispatcher.PostCount;
        clock.Advance(CriticalConfirmationState.DefaultConfirmWindow + TimeSpan.FromSeconds(1));
        dispatcher.PostCount.Should().Be(postsBeforeExpiry + 1, "the lapsed timer1 must marshal its callback through the dispatcher");
        sut.ShowConfirm.Should().BeTrue("timer1's callback is only queued — it must not mutate bound state before the drain");

        await sut.PressCapabilityAsync("fan.isOn", DeviceCommandValue.Toggle("fan.isOn", true));
        sut.ShowConfirm.Should().BeTrue();
        sut.PendingConfirmKey.Should().Be("fan.isOn");

        dispatcher.DrainPending();
        sut.ShowConfirm.Should().BeTrue("a superseded timer's late callback must not tear down the live re-arming");
        sut.PendingConfirmKey.Should().Be("fan.isOn", "the live arming's key must survive the stale callback");
    }

    [Fact]
    public async Task CriticalVessel_continuous_drag_dispatches_nothing_and_only_commit_arms_confirm()
    {
        var commands = new List<DeviceCommand>();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 7, 24, 12, 0, 0, TimeSpan.Zero));
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Cover,
        [
            new CapabilityAvailability("cover.position", CapabilityKind.Number, Controllable: true, "Position",
                Unit: "percent", Min: 0, Max: 100, IsCritical: true),
        ]);
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateDeviceDetail(id, canControl: true) with { AvailabilityDescriptor = descriptor }),
            SendCanonicalCommandHandler = (id, command, _) =>
            {
                commands.Add(command);
                return Task.FromResult(new DeviceCommandResponse(Guid.NewGuid(), id, command.Values[0].Key, "Accepted", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            },
        };
        var sut = BuildSut(apiClient, clock);
        await sut.LoadAsync(Guid.NewGuid());

        await sut.SetLevelContinuousCommand.ExecuteAsync(0.30);
        clock.Advance(TimeSpan.FromMilliseconds(200));
        await sut.SetLevelContinuousCommand.ExecuteAsync(0.60);
        clock.Advance(TimeSpan.FromMilliseconds(200));
        await sut.SetLevelContinuousCommand.ExecuteAsync(0.80);

        commands.Should().BeEmpty("a critical vessel must not actuate on any intermediate drag");
        sut.ShowConfirm.Should().BeFalse("an intermediate drag must not arm confirmation either");
        sut.Level.Should().BeApproximately(0.80, 1e-9, "the drag still updates the UI preview level");

        await sut.CommitLevelCommand.ExecuteAsync(null);
        sut.ShowConfirm.Should().BeTrue("the terminal commit is the single guarded actuation point");
        commands.Should().BeEmpty("even the release only arms — it dispatches on the confirming second commit");
    }

    [Fact]
    public async Task TurnAllOff_skips_critical_gangs_and_does_not_actuate_them_unconfirmed()
    {
        var commands = new List<DeviceCommand>();
        var strip = new RecordingChangeStripPresenter();
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Switch,
        [
            new CapabilityAvailability("switch.channels", CapabilityKind.Channel, Controllable: true, "Channels",
                ChannelLabels: [new ChannelLabel(0, "Left"), new ChannelLabel(1, "Right")], IsCritical: true),
        ]);
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(
                TestData.CreateSwitchDeviceDetail(id, gangCount: 2, labels: ["Left", "Right"], onGangs: new HashSet<int> { 0, 1 })
                    with { AvailabilityDescriptor = descriptor }),
            SendCanonicalCommandHandler = (id, command, _) =>
            {
                commands.Add(command);
                return Task.FromResult(new DeviceCommandResponse(Guid.NewGuid(), id, command.Values[0].Key, "Accepted", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            },
        };
        var sut = BuildSut(apiClient, changeStrip: strip);
        await sut.LoadAsync(Guid.NewGuid());

        await sut.TurnAllOffCommand.ExecuteAsync(null);

        commands.Should().BeEmpty("a critical gang must not be switched off by an unconfirmed bulk sweep");
        sut.HasTurnAllOff.Should().BeFalse("every gang is critical, so the button has nothing it may switch off");
        strip.Shown.Should().BeEmpty("nothing was switched, so there is no \"0 things changed\" strip");
    }

    [Fact]
    public async Task Confirm_affordance_expiry_follows_the_machines_window_not_the_default_constant()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 7, 24, 12, 0, 0, TimeSpan.Zero));
        var window = TimeSpan.FromSeconds(10);
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light,
        [
            new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, Controllable: true, "Power", IsCritical: true),
        ]);
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateDeviceDetail(id, canControl: true) with { AvailabilityDescriptor = descriptor }),
        };
        var sut = new DeviceDetailViewModel(apiClient, new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(),
            new ViewModeService(apiClient),
            timeProvider: clock, confirmWindow: window);
        await sut.LoadAsync(Guid.NewGuid());

        await sut.PressCapabilityAsync("light.isOn", DeviceCommandValue.Toggle("light.isOn", true));
        sut.ShowConfirm.Should().BeTrue();

        clock.Advance(CriticalConfirmationState.DefaultConfirmWindow + TimeSpan.FromSeconds(1));
        sut.ShowConfirm.Should().BeTrue("the affordance must expire on the machine's window, not the default constant");

        clock.Advance(TimeSpan.FromSeconds(6));
        sut.ShowConfirm.Should().BeFalse("once the machine's window lapses the affordance expires");
    }

    [Fact]
    public async Task Chart_pins_temperature_while_humidity_sparkline_plots_a_distinct_humidity_series()
    {
        var now = new DateTimeOffset(2026, 7, 24, 12, 0, 0, TimeSpan.Zero);
        var api = new DualMetricRecordingApiClient(now);
        var sut = new DeviceDetailViewModel(api, new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(),
            new ViewModeService(api),
            timeProvider: new MutableTimeProvider(now));

        await sut.LoadAsync(Guid.NewGuid());

        sut.ChartMetricName.Should().Be("temperature");
        sut.ChartSeries.Points.Select(point => point.Value).Should().Equal(20, 22);
        sut.HumidityChartSeries.Points.Select(point => point.Value).Should().Equal(55, 60);

        sut.HumidityChartSeries.Should().NotBeSameAs(sut.ChartSeries);
        sut.ChartSeries.Unit.Should().Be("°C");
        sut.HumidityChartSeries.Unit.Should().Be("%");
        sut.HasHumiditySeries.Should().BeTrue();
    }

    [Fact]
    public async Task Humidity_series_is_fetched_over_a_fixed_24h_window_independent_of_the_selected_segment()
    {
        var now = new DateTimeOffset(2026, 7, 24, 12, 0, 0, TimeSpan.Zero);
        var api = new DualMetricRecordingApiClient(now);
        var sut = new DeviceDetailViewModel(api, new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(),
            new ViewModeService(api),
            timeProvider: new MutableTimeProvider(now));

        await sut.LoadAsync(Guid.NewGuid());

        api.HumidityMetricRequested.Should().Be("humidity");
        api.HumidityFrom.Should().Be(now - TimeSpan.FromHours(24));
        api.HumidityTo.Should().Be(now);

        await sut.SelectSegmentCommand.ExecuteAsync(HistorySegment.Last7Days);
        api.HumidityFrom.Should().Be(now - TimeSpan.FromHours(24), "the sparkline is fixed 24 h regardless of the segment");
        api.HumidityTo.Should().Be(now);
    }

    [Fact]
    public async Task Absent_humidity_metric_yields_empty_series_and_hides_the_block()
    {
        var now = new DateTimeOffset(2026, 7, 24, 12, 0, 0, TimeSpan.Zero);
        var api = new DualMetricRecordingApiClient(now) { OmitHumidity = true };
        var sut = new DeviceDetailViewModel(api, new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(),
            new ViewModeService(api),
            timeProvider: new MutableTimeProvider(now));

        await sut.LoadAsync(Guid.NewGuid());

        sut.HumidityChartSeries.Should().BeSameAs(HistoryChartSeries.Empty);
        sut.HasHumiditySeries.Should().BeFalse();
        api.HumidityMetricRequested.Should().BeNull("no humidity metric means no humidity fetch is issued");
    }

    [Fact]
    public async Task Throwing_humidity_fetch_is_offline_safe_and_never_propagates()
    {
        var now = new DateTimeOffset(2026, 7, 24, 12, 0, 0, TimeSpan.Zero);
        var api = new DualMetricRecordingApiClient(now) { ThrowOnHumidity = true };
        var sut = new DeviceDetailViewModel(api, new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(),
            new ViewModeService(api),
            timeProvider: new MutableTimeProvider(now));

        var load = async () => await sut.LoadAsync(Guid.NewGuid());
        await load.Should().NotThrowAsync();

        sut.HumidityChartSeries.Should().BeSameAs(HistoryChartSeries.Empty);
        sut.HasHumiditySeries.Should().BeFalse();
        sut.ChartSeries.Points.Should().NotBeEmpty();
    }

    private static IReadOnlyList<CapabilityAvailability> ColourLightCapabilities() =>
    [
        new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, Controllable: true, "Power"),
        new CapabilityAvailability("light.brightness", CapabilityKind.Number, Controllable: true, "Brightness", Unit: "percent", Min: 0, Max: 100),
        new CapabilityAvailability("light.color", CapabilityKind.Color, Controllable: true, "Colour"),
    ];

    private static Dictionary<string, CanonicalCapabilityStateValue?> ColourLightState(double brightness) => new(StringComparer.OrdinalIgnoreCase)
    {
        ["light.isOn"] = new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: false),
        ["light.brightness"] = new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: brightness),
        ["light.color"] = null,
    };

    private static TypedDeviceDetailResponse CreateColourLightDetail(Guid id) =>
        TestData.CreateDeviceDetail(id, canControl: true) with
        {
            AvailabilityDescriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light, ColourLightCapabilities()),
            CanonicalState = ColourLightState(40),
        };

    private static DeviceStateChangedEvent ColourLightPush(Guid deviceId, double brightness) => new(
        deviceId, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "Fresh", "Light",
        CanonicalState: ColourLightState(brightness));

    private static TypedDeviceDetailResponse LightDefinition(Guid deviceId, params CapabilityAvailability[] capabilities) =>
        CreateColourLightDetail(deviceId) with { AvailabilityDescriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light, capabilities) };

    [Fact]
    public async Task A_definition_that_makes_a_capability_critical_asks_for_confirmation_on_the_sheet()
    {
        var deviceId = Guid.NewGuid();
        var commands = new List<DeviceCommand>();
        var updates = new FakeDeviceUpdatesClient();
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(CreateColourLightDetail(id)),
            HistoryHandler = (id, _, _) => Task.FromResult(TestData.CreateHistory(id)),
            SendCanonicalCommandHandler = (id, command, _) =>
            {
                commands.Add(command);
                return Task.FromResult(new DeviceCommandResponse(Guid.NewGuid(), id, command.Values[0].Key, "Accepted", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            },
        };
        using var sut = new DeviceDetailViewModel(apiClient, new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(apiClient));
        await sut.LoadAsync(deviceId);

        updates.Redefine(apiClient, LightDefinition(deviceId,
            new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, Controllable: true, "Power", IsCritical: true)));
        sut.ControlRows.OfType<ToggleControlRow>().Single().IsOn = true;

        commands.Should().BeEmpty();
        sut.ShowConfirm.Should().BeTrue();
    }

    [Fact]
    public async Task A_definition_with_no_descriptor_takes_the_controls_away()
    {
        var deviceId = Guid.NewGuid();
        var updates = new FakeDeviceUpdatesClient();
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(CreateColourLightDetail(id)),
            HistoryHandler = (id, _, _) => Task.FromResult(TestData.CreateHistory(id)),
        };
        using var sut = new DeviceDetailViewModel(apiClient, new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(apiClient));
        await sut.LoadAsync(deviceId);

        updates.Redefine(apiClient, CreateColourLightDetail(deviceId) with { AvailabilityDescriptor = null });

        sut.ControlRows.Should().BeEmpty();
        sut.CapabilityOptions.Should().BeEmpty();
        sut.Device!.AvailabilityDescriptor.Should().BeNull();
    }

    [Fact]
    public async Task A_change_during_a_reload_is_read_after_it()
    {
        var deviceId = Guid.NewGuid();
        var updates = new FakeDeviceUpdatesClient();
        var reload = new TaskCompletionSource<TypedDeviceDetailResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var changed = LightDefinition(deviceId,
            new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, Controllable: true, "Power", IsCritical: true));
        var reads = 0;
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => ++reads switch
            {
                1 => Task.FromResult(CreateColourLightDetail(id)),
                2 => reload.Task,
                _ => Task.FromResult(changed),
            },
            HistoryHandler = (id, _, _) => Task.FromResult(TestData.CreateHistory(id)),
        };
        using var sut = new DeviceDetailViewModel(apiClient, new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(apiClient));
        await sut.LoadAsync(deviceId);

        var reloading = sut.LoadAsync(deviceId);
        updates.RaiseDeviceChanged(deviceId);
        reads.Should().Be(2);
        reload.SetResult(CreateColourLightDetail(deviceId));
        await reloading;

        reads.Should().Be(3);
        sut.Device!.AvailabilityDescriptor!.Capabilities.Should().ContainSingle().Which.IsCritical.Should().BeTrue();
        sut.ControlRows.Should().ContainSingle();
    }

    [Fact]
    public async Task A_definition_of_another_device_leaves_the_shown_one_alone()
    {
        var deviceId = Guid.NewGuid();
        var updates = new FakeDeviceUpdatesClient();
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(CreateColourLightDetail(id)),
            HistoryHandler = (id, _, _) => Task.FromResult(TestData.CreateHistory(id)),
        };
        using var sut = new DeviceDetailViewModel(apiClient, new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(apiClient));
        await sut.LoadAsync(deviceId);
        var shown = sut.Device;

        updates.RaiseDeviceChanged(Guid.NewGuid());

        sut.Device.Should().BeSameAs(shown);
        sut.ControlRows.OfType<ColorControlRow>().Should().ContainSingle();
    }

    [Fact]
    public async Task A_reread_after_a_command_that_left_before_a_definition_does_not_undo_it()
    {
        var deviceId = Guid.NewGuid();
        var updates = new FakeDeviceUpdatesClient();
        var reread = new TaskCompletionSource<TypedDeviceDetailResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        TypedDeviceDetailResponse changed = null!;
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => ++reads switch
            {
                1 => Task.FromResult(CreateColourLightDetail(id)),
                2 => reread.Task,
                _ => Task.FromResult(changed),
            },
            HistoryHandler = (id, _, _) => Task.FromResult(TestData.CreateHistory(id)),
            SendCanonicalCommandHandler = (id, command, _) =>
                Task.FromResult(new DeviceCommandResponse(Guid.NewGuid(), id, command.Values[0].Key, "Accepted", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)),
        };
        using var sut = new DeviceDetailViewModel(apiClient, new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(apiClient));
        await sut.LoadAsync(deviceId);

        var sending = sut.SetLevelContinuousCommand.ExecuteAsync(0.9);
        reads.Should().Be(2);
        changed = LightDefinition(deviceId,
            new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, Controllable: true, "Power", IsCritical: true));
        updates.RaiseDeviceChanged(deviceId);
        reread.SetResult(CreateColourLightDetail(deviceId));
        await sending;

        sut.Device!.AvailabilityDescriptor!.Capabilities.Should().ContainSingle().Which.IsCritical.Should().BeTrue();
    }

    [Fact]
    public async Task A_live_state_push_keeps_an_in_flight_colour_edit()
    {
        var deviceId = Guid.NewGuid();
        var updates = new FakeDeviceUpdatesClient();
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(CreateColourLightDetail(id)),
            HistoryHandler = (id, _, _) => Task.FromResult(TestData.CreateHistory(id)),
        };
        var sut = new DeviceDetailViewModel(
            apiClient,
            new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(new FakeReeveApiClient()));

        await sut.LoadAsync(deviceId);

        var colour = sut.ControlRows.OfType<ColorControlRow>().Should().ContainSingle().Subject;
        colour.Hex.Should().Be("#FFFFFF", "an unreported colour opens on the white default");

        colour.Pick(120, 100);
        colour.Hex.Should().Be("#00FF00");

        updates.Redefine(apiClient, LightDefinition(deviceId, [.. ColourLightCapabilities()]));
        updates.RaiseDeviceStateChanged(ColourLightPush(deviceId, brightness: 55));

        sut.ControlRows.OfType<ColorControlRow>().Should().ContainSingle()
            .Which.Should().BeSameAs(colour, "an unchanged control surface must keep its live rows");
        colour.Hue.Should().Be(120, "the user's in-flight colour must survive a value push");
        colour.Saturation.Should().Be(100);
        colour.Hex.Should().Be("#00FF00");
        sut.ControlRows.OfType<NumberControlRow>().Single(row => row.Key == "light.brightness")
            .Value.Should().Be(55, "the rest of the surface still tracks the device");
    }

    [Fact]
    public async Task A_live_state_push_keeps_a_half_typed_text_entry()
    {
        var deviceId = Guid.NewGuid();
        var updates = new FakeDeviceUpdatesClient();
        var capabilities = new CapabilityAvailability[]
        {
            new("light.isOn", CapabilityKind.Toggle, Controllable: true, "Power"),
            new("light.effect", CapabilityKind.Text, Controllable: true, "Effect"),
        };

        static Dictionary<string, CanonicalCapabilityStateValue?> State(bool isOn) => new(StringComparer.OrdinalIgnoreCase)
        {
            ["light.isOn"] = new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: isOn),
            ["light.effect"] = null,
        };

        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TestData.CreateDeviceDetail(id, canControl: true) with
            {
                AvailabilityDescriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light, capabilities),
                CanonicalState = State(isOn: false),
            }),
            HistoryHandler = (id, _, _) => Task.FromResult(TestData.CreateHistory(id)),
        };
        var sut = new DeviceDetailViewModel(
            apiClient,
            new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(new FakeReeveApiClient()));

        await sut.LoadAsync(deviceId);
        var text = sut.ControlRows.OfType<TextControlRow>().Should().ContainSingle().Subject;
        text.Value = "candle fli";

        updates.Redefine(apiClient, sut.Device!);
        updates.RaiseDeviceStateChanged(new DeviceStateChangedEvent(
            deviceId, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "Fresh", "Light", State(isOn: true)));

        sut.ControlRows.OfType<TextControlRow>().Should().ContainSingle()
            .Which.Should().BeSameAs(text, "an unchanged control surface must keep its live rows");
        sut.ControlRows.OfType<TextControlRow>().Single().Value
            .Should().Be("candle fli", "a value push must not retype the user's entry");
        sut.ControlRows.OfType<ToggleControlRow>().Single(row => row.Key == "light.isOn")
            .IsOn.Should().BeTrue("the toggle still follows the device");
    }

    [Fact]
    public async Task A_re_declared_descriptor_that_adds_a_capability_still_rebuilds_the_surface()
    {
        var deviceId = Guid.NewGuid();
        var updates = new FakeDeviceUpdatesClient();
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(CreateColourLightDetail(id)),
            HistoryHandler = (id, _, _) => Task.FromResult(TestData.CreateHistory(id)),
        };
        var sut = new DeviceDetailViewModel(
            apiClient,
            new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(new FakeReeveApiClient()));

        await sut.LoadAsync(deviceId);
        sut.ControlRows.Should().HaveCount(3);

        var extended = ColourLightCapabilities()
            .Append(new CapabilityAvailability("light.colorTemperature", CapabilityKind.Number, Controllable: true, "Colour temperature", Unit: "kelvin", Min: 2700, Max: 6500))
            .ToArray();
        updates.Redefine(apiClient, LightDefinition(deviceId, extended));

        sut.ControlRows.Should().HaveCount(4);
        sut.ControlRows.OfType<NumberControlRow>().Should().Contain(row => row.Key == "light.colorTemperature");
    }

    [Fact]
    public async Task A_re_declared_descriptor_that_withdraws_a_capability_still_rebuilds_the_surface()
    {
        var deviceId = Guid.NewGuid();
        var updates = new FakeDeviceUpdatesClient();
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(CreateColourLightDetail(id)),
            HistoryHandler = (id, _, _) => Task.FromResult(TestData.CreateHistory(id)),
        };
        var sut = new DeviceDetailViewModel(
            apiClient,
            new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(new FakeReeveApiClient()));

        await sut.LoadAsync(deviceId);
        sut.ControlRows.OfType<ColorControlRow>().Should().ContainSingle();

        var withoutColour = ColourLightCapabilities().Where(capability => capability.Kind != CapabilityKind.Color).ToArray();
        updates.Redefine(apiClient, LightDefinition(deviceId, withoutColour));

        sut.ControlRows.OfType<ColorControlRow>().Should().BeEmpty("a withdrawn capability must leave the sheet");
        sut.ControlRows.Should().HaveCount(2);
    }

}

internal sealed class MutableTimeProvider : TimeProvider
{
    private DateTimeOffset now;
    private readonly List<FakeTimer> timers = [];

    public MutableTimeProvider(DateTimeOffset start) => now = start;

    public int ActiveTimerCount => timers.Count(t => t.IsArmed);

    public override DateTimeOffset GetUtcNow() => now;

    public void Advance(TimeSpan by)
    {
        now += by;
        foreach (var timer in timers.ToArray())
        {
            timer.MaybeFire(now);
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new FakeTimer(this, callback, state, DueFor(dueTime));
        timers.Add(timer);
        return timer;
    }

    private DateTimeOffset? DueFor(TimeSpan dueTime) => dueTime == Timeout.InfiniteTimeSpan ? null : now + dueTime;

    private void Remove(FakeTimer timer) => timers.Remove(timer);

    private sealed class FakeTimer : ITimer
    {
        private readonly MutableTimeProvider owner;
        private readonly TimerCallback callback;
        private readonly object? state;
        private DateTimeOffset? dueAt;

        public bool IsArmed => dueAt is not null;

        public FakeTimer(MutableTimeProvider owner, TimerCallback callback, object? state, DateTimeOffset? dueAt)
        {
            this.owner = owner;
            this.callback = callback;
            this.state = state;
            this.dueAt = dueAt;
        }

        public void MaybeFire(DateTimeOffset instant)
        {
            if (dueAt is { } due && instant >= due)
            {
                dueAt = null;
                callback(state);
            }
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            dueAt = owner.DueFor(dueTime);
            return true;
        }

        public void Dispose() => owner.Remove(this);

        public ValueTask DisposeAsync()
        {
            owner.Remove(this);
            return ValueTask.CompletedTask;
        }
    }
}

internal sealed class RecordingFavouritesService : IFavouritesService
{
    private readonly HashSet<Guid> ids;

    public RecordingFavouritesService(IEnumerable<Guid>? seed = null) => ids = seed is null ? [] : [.. seed];

    public int AddCalls { get; private set; }

    public int RemoveCalls { get; private set; }

    public Task<IReadOnlyList<Guid>> GetAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<Guid>>(ids.ToList());

    public Task<FavouriteWriteResult> AddAsync(Guid deviceId, CancellationToken ct = default)
    {
        AddCalls++;
        ids.Add(deviceId);
        return Task.FromResult(new FavouriteWriteResult(ids.ToList(), true));
    }

    public Task<FavouriteWriteResult> RemoveAsync(Guid deviceId, CancellationToken ct = default)
    {
        RemoveCalls++;
        ids.Remove(deviceId);
        return Task.FromResult(new FavouriteWriteResult(ids.ToList(), true));
    }
}

internal sealed class RecordingChangeStripPresenter : IChangeStripPresenter
{
    public List<ChangeStripState> Shown { get; } = [];

    public void Show(ChangeStripState state) => Shown.Add(state);
}

internal sealed class RangeRecordingApiClient : IReeveApiClient
{
    public DateTimeOffset? HistoryFrom { get; private set; }

    public DateTimeOffset? HistoryTo { get; private set; }

    public DateTimeOffset? ChartFrom { get; private set; }

    public DateTimeOffset? ChartTo { get; private set; }

    public int ChartCalls { get; private set; }

    public Task<DeviceAreaLabelsResponse> GetDeviceAreaLabelsAsync(Guid deviceId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<TypedDeviceDetailResponse> GetDeviceAsync(Guid deviceId, CancellationToken cancellationToken = default)
        => Task.FromResult(TestData.CreateDeviceDetail(deviceId, canControl: true));

    public Task<DeviceHistoryResponse> GetDeviceHistoryAsync(Guid deviceId, string? metricName = null, DateTimeOffset? fromUtc = null, DateTimeOffset? toUtc = null, int? limit = null, CancellationToken cancellationToken = default)
    {
        if (fromUtc is not null || toUtc is not null)
        {
            HistoryFrom = fromUtc;
            HistoryTo = toUtc;
        }

        return Task.FromResult(TestData.CreateHistory(deviceId));
    }

    public Task<HistoricalChartResponse> GetChartSeriesAsync(Guid deviceId, string metricName, DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken cancellationToken = default)
    {
        ChartCalls++;
        ChartFrom = fromUtc;
        ChartTo = toUtc;
        return Task.FromResult(new HistoricalChartResponse(fromUtc, toUtc, "1 hour",
            [new ChartSeriesResult(deviceId, "Device", metricName, null, "%", [new ChartDataPoint(fromUtc, 10), new ChartDataPoint(toUtc, 20)])]));
    }

    public Task<IReadOnlyCollection<RoomResponse>> GetRoomsAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<IReadOnlyCollection<TypedDeviceSummaryResponse>> GetDevicesAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<IReadOnlyCollection<SceneSummaryResponse>> GetScenesAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<MainMeterDevicesResponse> GetMainMeterDevicesAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<SceneActivationResult> ActivateSceneAsync(Guid sceneId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<DeviceCommandResponse> SendCanonicalCommandAsync(Guid deviceId, DeviceCommand command, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<DeviceMetadataResponse> UpdateDeviceMetadataAsync(Guid deviceId, UpdateDeviceMetadataRequest request, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<DeviceAssignmentResponse> UpdateDeviceAssignmentAsync(Guid deviceId, UpdateDeviceAssignmentRequest request, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<PagedResult<LogicalDeviceDto>> GetLogicalDevicesAsync(int pageIndex = 0, int pageSize = 20, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<LogicalDeviceDto> GetLogicalDeviceAsync(Guid logicalDeviceId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<IReadOnlyCollection<AutomationSummaryResponse>> GetAutomationsAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task UpdateMyLocationAsync(UpdateUserLocationRequest request, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<UserLocationResponse> GetMyLatestLocationAsync(DeviceKind? deviceKind = null, string? reporterLabel = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<UserLocationResponse> GetUserLatestLocationAsync(Guid userId, DeviceKind? deviceKind = null, string? reporterLabel = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<IReadOnlyCollection<UserLocationResponse>> GetLatestUserLocationsAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<IReadOnlyCollection<UserLocationResponse>> GetMyLatestDeviceLocationsAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<UserPreferencesResponse> GetMyPreferencesAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<UserPreferencesResponse> AddFavouriteAsync(Guid deviceId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<UserPreferencesResponse> RemoveFavouriteAsync(Guid deviceId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<IReadOnlyCollection<AdminUserResponse>> GetUsersAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<AdminUserResponse> UpdateUserAsync(Guid userId, UpdateAdminUserRequest request, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<IReadOnlyCollection<UserDeviceAccessResponse>> GetUserDeviceAccessAsync(Guid userId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<UserDeviceAccessResponse> UpdateUserDeviceAccessAsync(Guid userId, Guid deviceId, UpdateUserDeviceAccessRequest request, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<IReadOnlyCollection<AuditEntryResponse>> GetAuditEntriesAsync(AuditLogFilter filter, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<HomeResponse> GetHomeAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<HomeResponse> UpdateHomeLocationAsync(UpdateHomeLocationRequest request, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<string?> GetServerVersionAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
}

internal sealed class DualMetricRecordingApiClient : IReeveApiClient
{
    private readonly DateTimeOffset baseTime;

    public DualMetricRecordingApiClient(DateTimeOffset baseTime) => this.baseTime = baseTime;

    public bool OmitHumidity { get; set; }

    public bool ThrowOnHumidity { get; set; }

    public string? HumidityMetricRequested { get; private set; }

    public DateTimeOffset? HumidityFrom { get; private set; }

    public DateTimeOffset? HumidityTo { get; private set; }

    public Task<DeviceAreaLabelsResponse> GetDeviceAreaLabelsAsync(Guid deviceId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<TypedDeviceDetailResponse> GetDeviceAsync(Guid deviceId, CancellationToken cancellationToken = default)
        => Task.FromResult(TestData.CreateDeviceDetail(deviceId, canControl: false));

    public Task<DeviceHistoryResponse> GetDeviceHistoryAsync(Guid deviceId, string? metricName = null, DateTimeOffset? fromUtc = null, DateTimeOffset? toUtc = null, int? limit = null, CancellationToken cancellationToken = default)
    {
        if (string.Equals(metricName, "humidity", StringComparison.OrdinalIgnoreCase))
        {
            HumidityMetricRequested = metricName;
            HumidityFrom = fromUtc;
            HumidityTo = toUtc;
            if (ThrowOnHumidity)
            {
                throw new InvalidOperationException("humidity offline");
            }
        }

        var samples = new List<DeviceTelemetrySampleResponse>
        {
            new(Guid.NewGuid(), baseTime.AddMinutes(-30), "temperature", 20, null, null, "°C", "good"),
            new(Guid.NewGuid(), baseTime.AddMinutes(-10), "temperature", 22, null, null, "°C", "good"),
        };

        if (!OmitHumidity)
        {
            samples.Add(new(Guid.NewGuid(), baseTime.AddMinutes(-30), "humidity", 55, null, null, "%", "good"));
            samples.Add(new(Guid.NewGuid(), baseTime.AddMinutes(-10), "humidity", 60, null, null, "%", "good"));
        }

        return Task.FromResult(new DeviceHistoryResponse(deviceId, baseTime.AddHours(-1), baseTime, samples, []));
    }

    public Task<HistoricalChartResponse> GetChartSeriesAsync(Guid deviceId, string metricName, DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken cancellationToken = default)
        => Task.FromResult(new HistoricalChartResponse(fromUtc, toUtc, "1 hour",
            [new ChartSeriesResult(deviceId, "Device", metricName, null, "°C", [new ChartDataPoint(fromUtc, 20), new ChartDataPoint(toUtc, 22)])]));

    public Task<IReadOnlyCollection<RoomResponse>> GetRoomsAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<IReadOnlyCollection<TypedDeviceSummaryResponse>> GetDevicesAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<IReadOnlyCollection<SceneSummaryResponse>> GetScenesAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<MainMeterDevicesResponse> GetMainMeterDevicesAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<SceneActivationResult> ActivateSceneAsync(Guid sceneId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<DeviceCommandResponse> SendCanonicalCommandAsync(Guid deviceId, DeviceCommand command, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<DeviceMetadataResponse> UpdateDeviceMetadataAsync(Guid deviceId, UpdateDeviceMetadataRequest request, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<DeviceAssignmentResponse> UpdateDeviceAssignmentAsync(Guid deviceId, UpdateDeviceAssignmentRequest request, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<PagedResult<LogicalDeviceDto>> GetLogicalDevicesAsync(int pageIndex = 0, int pageSize = 20, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<LogicalDeviceDto> GetLogicalDeviceAsync(Guid logicalDeviceId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<IReadOnlyCollection<AutomationSummaryResponse>> GetAutomationsAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task UpdateMyLocationAsync(UpdateUserLocationRequest request, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<UserLocationResponse> GetMyLatestLocationAsync(DeviceKind? deviceKind = null, string? reporterLabel = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<UserLocationResponse> GetUserLatestLocationAsync(Guid userId, DeviceKind? deviceKind = null, string? reporterLabel = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<IReadOnlyCollection<UserLocationResponse>> GetLatestUserLocationsAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<IReadOnlyCollection<UserLocationResponse>> GetMyLatestDeviceLocationsAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<UserPreferencesResponse> GetMyPreferencesAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<UserPreferencesResponse> AddFavouriteAsync(Guid deviceId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<UserPreferencesResponse> RemoveFavouriteAsync(Guid deviceId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<IReadOnlyCollection<AdminUserResponse>> GetUsersAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<AdminUserResponse> UpdateUserAsync(Guid userId, UpdateAdminUserRequest request, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<IReadOnlyCollection<UserDeviceAccessResponse>> GetUserDeviceAccessAsync(Guid userId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<UserDeviceAccessResponse> UpdateUserDeviceAccessAsync(Guid userId, Guid deviceId, UpdateUserDeviceAccessRequest request, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<IReadOnlyCollection<AuditEntryResponse>> GetAuditEntriesAsync(AuditLogFilter filter, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<HomeResponse> GetHomeAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<HomeResponse> UpdateHomeLocationAsync(UpdateHomeLocationRequest request, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<string?> GetServerVersionAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
}
