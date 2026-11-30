using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.Navigation;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Tests;

public sealed class TileToggleTests
{
    private static readonly Guid Id = Guid.Parse("aaaaaaaa-0000-0000-0000-00000000000a");
    private static readonly Guid Room = Guid.Parse("99999999-8888-7777-6666-555555555555");
    private static readonly DateTimeOffset Now = new(2026, 7, 22, 21, 2, 0, TimeSpan.Zero);

    private static CanonicalCapabilityStateValue On(bool on) => new(CapabilityKind.Toggle, Toggle: on);

    private static TypedDeviceSummaryResponse Device(
        string type,
        DeviceType descriptorType,
        CapabilityAvailability[] capabilities,
        Dictionary<string, CanonicalCapabilityStateValue?> state,
        bool canControl = true,
        string availability = "online") =>
        new(
            Id: Id,
            SourceId: "src",
            FriendlyName: "Device",
            DeviceType: type,
            Availability: availability,
            RoomId: Room,
            RoomName: "Room",
            CategoryId: null,
            CategoryKey: null,
            CategoryName: null,
            CapturedAtUtc: Now,
            LastSeenAtUtc: Now,
            Freshness: "fresh",
            IsControllable: true,
            EffectiveAccess: new EffectiveDeviceAccessResponse(Id, canControl, canControl, "test", null),
            UnmappedProperties: Array.Empty<UnmappedPropertyResponse>(),
            Capabilities: null,
            AvailabilityDescriptor: new CapabilityAvailabilityDescriptor(descriptorType, capabilities),
            CanonicalState: state);

    private static TypedDeviceSummaryResponse Light(bool on, bool controllable = true, bool critical = false, bool canControl = true) =>
        Device(
            "light",
            DeviceType.Light,
            [new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, controllable, "Power", IsCritical: critical)],
            new() { ["light.isOn"] = On(on) },
            canControl);

    private static TypedDeviceSummaryResponse Outlet(params bool[] gangs)
    {
        var declared = gangs.Select((_, i) => new ChannelDeclaration(i + 1, null, $"Gang {i + 1}")).ToArray();
        var state = new Dictionary<string, CanonicalCapabilityStateValue?>();
        for (var i = 0; i < gangs.Length; i++)
        {
            state[$"outlet.channels[{i + 1}].isOn"] = On(gangs[i]);
        }

        return Device(
            "outlet",
            DeviceType.Outlet,
            [new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, true, "Channels") { Channels = declared }],
            state);
    }

    private static TypedDeviceSummaryResponse WithQuickAction(TypedDeviceSummaryResponse device, string quickAction) =>
        device with { BasicTilePreferences = new BasicTilePreferencesDto(quickAction, BasicTileStateLineDto.Auto, BasicTileVisibility.Auto) };

    private static TypedDeviceSummaryResponse Gangs(
        string type = "outlet",
        DeviceType descriptorType = DeviceType.Outlet,
        bool critical = false,
        params (bool Controllable, bool? On)[] gangs)
    {
        var declared = gangs.Select((g, i) => new ChannelDeclaration(i + 1, null, $"Gang {i + 1}", g.Controllable)).ToArray();
        var state = new Dictionary<string, CanonicalCapabilityStateValue?>();
        for (var i = 0; i < gangs.Length; i++)
        {
            if (gangs[i].On is bool on)
            {
                state[$"{type}.channels[{i + 1}].isOn"] = On(on);
            }
        }

        return Device(
            type,
            descriptorType,
            [new CapabilityAvailability($"{type}.channels", CapabilityKind.Channel, true, "Channels", IsCritical: critical) { Channels = declared }],
            state);
    }

    private static TypedDeviceSummaryResponse Scalar(string type, DeviceType descriptorType, string key, bool? on, bool controllable = true) =>
        Device(
            type,
            descriptorType,
            [new CapabilityAvailability(key, CapabilityKind.Toggle, controllable, "Power")],
            on is bool value ? new() { [key] = On(value) } : new());

    private static TypedDeviceDetailResponse Read(TypedDeviceSummaryResponse device) =>
        TestData.CreateDeviceDetail(device.Id) with
        {
            Availability = device.Availability,
            CapturedAtUtc = Now.AddSeconds(5),
            EffectiveAccess = device.EffectiveAccess,
            AvailabilityDescriptor = device.AvailabilityDescriptor,
            CanonicalState = device.CanonicalState,
        };

    private static async Task<HomeViewModel> Opened(
        TypedDeviceSummaryResponse device,
        FakeReeveApiClient api,
        FakeDeviceUpdatesClient? updates = null)
    {
        api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>([device]);
        var sut = new HomeViewModel(api, new FakeOfflineCacheStore(), new FakeNavigator(), updates ?? new FakeDeviceUpdatesClient(), new ViewModeService(new FakeReeveApiClient()));
        await sut.InitializeAsync();
        return sut;
    }

    private static DeviceCommandResponse Accepted(Guid id) => new(Guid.NewGuid(), id, "set", "Accepted", null, Now, Now);

    private static bool StateOf(TypedDeviceSummaryResponse device, string key) =>
        device.CanonicalState![key]!.Toggle == true;

    [Fact]
    public void A_light_that_declares_a_controllable_on_off_has_a_switch_whose_tap_flips_it()
    {
        var off = Light(on: false);
        TileToggle.CanToggle(off).Should().BeTrue();
        TileToggle.IsEnabled(off).Should().BeTrue();
        TileToggle.Build(off)!.Values.Should().ContainSingle().Which.Should().BeEquivalentTo(DeviceCommandValue.Toggle("light.isOn", true));

        TileToggle.Build(Light(on: true))!.Values.Single().BoolValue.Should().BeFalse();
    }

    [Fact]
    public void A_device_whose_critical_flags_cannot_be_read_has_no_one_tap_switch_but_a_plain_one_has()
    {
        TileToggle.CanToggle(Light(on: true) with { AvailabilityDescriptor = null }).Should().BeFalse();
        TileToggle.CanToggle(Light(on: true)).Should().BeTrue();
    }

    [Fact]
    public void A_device_that_declares_no_controllable_on_off_has_no_switch()
    {
        TileToggle.CanToggle(Light(on: true, controllable: false)).Should().BeFalse("the on/off is read-only");
        TileToggle.Build(Light(on: true, controllable: false)).Should().BeNull();
        TileToggle.CanToggle(Light(on: true, critical: true)).Should().BeFalse("a critical capability is confirmed in the sheet");
        TileToggle.CanToggle(Light(on: true, canControl: false)).Should().BeFalse("the user may not control it");
        TileToggle.CanToggle(Gangs(critical: true, gangs: [(true, false), (true, false)])).Should().BeFalse("a critical gang is confirmed in the sheet");

        var sensor = Device("sensor", DeviceType.Sensor, [new CapabilityAvailability("sensor.temperature", CapabilityKind.Number, false, "Temperature", Unit: "celsius")], new() { ["sensor.temperature"] = new(CapabilityKind.Number, Number: 21) });
        TileToggle.CanToggle(sensor).Should().BeFalse();
    }

    [Theory]
    [InlineData("fan", DeviceType.Fan, "fan.isOn")]
    [InlineData("valve", DeviceType.Valve, "valve.isOpen")]
    [InlineData("siren", DeviceType.Siren, "siren.isOn")]
    [InlineData("humidifier", DeviceType.Humidifier, "humidifier.isOn")]
    [InlineData("waterheater", DeviceType.WaterHeater, "waterheater.isOn")]
    public void Every_category_the_web_gives_a_power_action_gets_a_switch(string type, DeviceType descriptorType, string key)
    {
        var device = Scalar(type, descriptorType, key, on: false);

        TileToggle.CanToggle(device).Should().BeTrue();
        TileToggle.Build(device)!.Values.Should().ContainSingle().Which.Key.Should().Be(key);
    }

    [Theory]
    [InlineData("climate", DeviceType.Climate, "climate.isOn")]
    [InlineData("mediaplayer", DeviceType.MediaPlayer, "mediaplayer.isOn")]
    [InlineData("vacuum", DeviceType.Vacuum, "vacuum.isOn")]
    [InlineData("camera", DeviceType.Camera, "camera.isOn")]
    [InlineData("lock", DeviceType.Lock, "lock.isOn")]
    [InlineData("mystery", DeviceType.Unknown, "mystery.isOn")]
    public void A_category_the_web_gives_no_power_action_gets_no_switch_even_with_a_controllable_on_off(string type, DeviceType descriptorType, string key)
    {
        TileToggle.CanToggle(Scalar(type, descriptorType, key, on: true)).Should().BeFalse();
    }

    [Fact]
    public void A_light_whose_on_off_is_read_only_gets_no_switch_even_with_a_dimmer()
    {
        var light = Device(
            "light",
            DeviceType.Light,
            [
                new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, false, "Power"),
                new CapabilityAvailability("light.brightness", CapabilityKind.Number, true, "Brightness", Min: 0, Max: 100),
            ],
            new() { ["light.isOn"] = On(true) });

        TileToggle.CanToggle(light).Should().BeFalse("the dimmer is the tile's action, and it is not a switch");
    }

    [Fact]
    public void A_single_gang_outlet_switches_that_gang()
    {
        var outlet = Gangs(gangs: [(true, true)]);

        TileToggle.Build(outlet)!.Values.Should().ContainSingle().Which.Key.Should().Be("outlet.channels[1].isOn");
        TileToggle.Build(outlet)!.Values.Single().BoolValue.Should().BeFalse();
    }

    [Fact]
    public void Several_controllable_gangs_share_one_switch_that_turns_all_off_when_any_is_on_else_on()
    {
        var anyOn = TileToggle.Build(Gangs(gangs: [(true, true), (true, false)]))!;
        anyOn.Values.Select(v => v.Key).Should().Equal("outlet.channels[1].isOn", "outlet.channels[2].isOn");
        anyOn.Values.Should().NotBeEmpty().And.OnlyContain(v => v.BoolValue == false);

        TileToggle.Build(Gangs(gangs: [(true, false), (true, false)]))!.Values.Should().NotBeEmpty().And.OnlyContain(v => v.BoolValue == true);
    }

    [Fact]
    public void A_gang_the_device_does_not_allow_is_neither_shown_nor_commanded_by_the_grouped_switch()
    {
        var outlet = Gangs(gangs: [(true, false), (true, false), (false, true)]);

        TileToggle.Resolve(outlet)!.IsOn.Should().BeFalse();
        var command = TileToggle.Build(outlet)!;
        command.Values.Select(v => v.Key).Should().Equal("outlet.channels[1].isOn", "outlet.channels[2].isOn");
        command.Values.Should().NotBeEmpty().And.OnlyContain(v => v.BoolValue == true);
    }

    [Fact]
    public void A_device_with_one_controllable_gang_among_several_has_no_switch_because_it_could_never_flip_the_whole_device()
    {
        var outlet = Gangs(gangs: [(true, false), (false, true)]);

        TileToggle.CanToggle(outlet).Should().BeFalse();
        TileToggle.Build(outlet).Should().BeNull();
        DeviceTileState.From(outlet, Now).CanToggle.Should().BeFalse();
        DeviceTileState.From(outlet, Now).IsOn.Should().BeTrue("the tile's tone still counts every gang");
    }

    [Fact]
    public void A_quick_action_of_none_removes_the_switch_from_every_kind_of_device()
    {
        TileToggle.CanToggle(WithQuickAction(Light(on: true), "none")).Should().BeFalse();
        TileToggle.CanToggle(WithQuickAction(Gangs(gangs: [(true, true), (true, true)]), "none")).Should().BeFalse();
        TileToggle.CanToggle(WithQuickAction(Gangs(gangs: [(true, true)]), "none")).Should().BeFalse();
        DeviceTileState.From(WithQuickAction(Light(on: true), "none"), Now).CanToggle.Should().BeFalse();
        TileToggle.CanToggle(WithQuickAction(Light(on: true), "auto")).Should().BeTrue();
    }

    [Fact]
    public void A_chosen_gang_is_the_only_one_the_switch_shows_and_drives()
    {
        var outlet = WithQuickAction(Gangs(gangs: [(true, true), (true, false)]), "outlet.channels[2].isOn");

        var plan = TileToggle.Resolve(outlet)!;
        plan.Keys.Should().Equal("outlet.channels[2].isOn");
        plan.IsOn.Should().BeFalse("gang 1 is on but is not the one the switch drives");
        var command = TileToggle.Build(outlet)!;
        command.Values.Should().ContainSingle().Which.Should().BeEquivalentTo(DeviceCommandValue.Toggle("outlet.channels[2].isOn", true));
    }

    [Fact]
    public void A_chosen_key_that_no_longer_qualifies_leaves_the_tile_without_a_switch_instead_of_falling_back()
    {
        var readOnlyGang = WithQuickAction(Gangs(gangs: [(true, false), (true, false), (false, false)]), "outlet.channels[3].isOn");
        TileToggle.CanToggle(readOnlyGang).Should().BeFalse("the chosen gang became read-only, and the grouped switch is only for auto");

        TileToggle.CanToggle(WithQuickAction(Gangs(gangs: [(true, false), (true, false)]), "outlet.channels[9].isOn")).Should().BeFalse();
        TileToggle.CanToggle(WithQuickAction(Light(on: true), "light.brightness")).Should().BeFalse("a Number the device does not declare is not a switch");
    }

    [Fact]
    public void An_on_off_that_never_reported_has_a_disabled_switch_that_sends_nothing()
    {
        var light = Scalar("light", DeviceType.Light, "light.isOn", on: null);

        TileToggle.CanToggle(light).Should().BeTrue("the web draws the control, disabled");
        TileToggle.IsEnabled(light).Should().BeFalse();
        TileToggle.Build(light).Should().BeNull();

        var tile = DeviceTileState.From(light, Now);
        tile.CanToggle.Should().BeTrue();
        tile.ToggleEnabled.Should().BeFalse();
    }

    [Fact]
    public void A_grouped_switch_is_disabled_only_while_none_of_its_gangs_has_reported()
    {
        var none = Gangs(gangs: [(true, null), (true, null)]);
        TileToggle.IsEnabled(none).Should().BeFalse();
        TileToggle.Build(none).Should().BeNull();

        var some = Gangs(gangs: [(true, null), (true, true)]);
        TileToggle.IsEnabled(some).Should().BeTrue();
        TileToggle.Build(some)!.Values.Should().NotBeEmpty().And.OnlyContain(v => v.BoolValue == false);
    }

    [Fact]
    public void The_tile_carries_a_switch_only_when_it_can_be_used_and_the_device_is_reachable()
    {
        var on = DeviceTileState.From(Light(on: true), Now);
        on.CanToggle.Should().BeTrue();
        on.ToggleOn.Should().BeTrue();
        on.ToggleEnabled.Should().BeTrue();
        DeviceTileState.From(Light(on: false), Now).ToggleOn.Should().BeFalse();
        DeviceTileState.From(Light(on: true, controllable: false), Now).CanToggle.Should().BeFalse();

        var offline = Light(on: true) with { Availability = "offline" };
        var tile = DeviceTileState.From(offline, Now);
        tile.CanToggle.Should().BeFalse("an offline tile offers no switch");
        tile.IsOffline.Should().BeTrue();
        tile.Tone.Should().Be(TileTone.None);
    }

    [Fact]
    public async Task An_orphaned_device_offers_no_switch_and_a_tap_sends_nothing()
    {
        var orphaned = Light(on: true) with { Availability = "orphaned" };
        DeviceTileState.From(orphaned, Now).CanToggle.Should().BeFalse();
        var sent = 0;
        var api = new FakeReeveApiClient
        {
            SendCanonicalCommandHandler = (id, _, _) =>
            {
                sent++;
                return Task.FromResult(Accepted(id));
            },
        };
        var sut = await Opened(orphaned, api);

        await sut.ToggleDeviceAsync(Id);

        sent.Should().Be(0);
    }

    [Fact]
    public async Task Tapping_the_switch_sends_the_command_and_shows_the_new_state_at_once()
    {
        var sent = new List<DeviceCommand>();
        var api = new FakeReeveApiClient
        {
            SendCanonicalCommandHandler = (id, command, _) =>
            {
                sent.Add(command);
                return Task.FromResult(Accepted(id));
            },
            DeviceHandler = (_, _) => Task.FromResult(Read(TileToggle.Echo(Light(on: false), DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Toggle("light.isOn", true))))),
        };
        var sut = await Opened(Light(on: false), api);

        await sut.ToggleDeviceAsync(Id);

        sent.Should().ContainSingle().Which.Values.Single().BoolValue.Should().BeTrue();
        StateOf(sut.AllDevices.Single(), "light.isOn").Should().BeTrue();
        sut.ToggleNotice.Should().BeEmpty();
    }

    [Fact]
    public async Task A_refused_command_puts_the_tile_back_and_says_so()
    {
        var api = new FakeReeveApiClient { SendCanonicalCommandHandler = (_, _, _) => throw new WriteRefusedException() };
        var sut = await Opened(Light(on: false), api);

        await sut.ToggleDeviceAsync(Id);

        StateOf(sut.AllDevices.Single(), "light.isOn").Should().BeFalse();
        sut.ToggleNotice.Should().Be(WriteOutcomeHandler.RefusedNotice);
        sut.HasToggleNotice.Should().BeTrue();
    }

    [Fact]
    public async Task A_request_timeout_does_not_escape_and_puts_the_tile_back()
    {
        var api = new FakeReeveApiClient { SendCanonicalCommandHandler = (_, _, _) => throw new TaskCanceledException("timeout") };
        var sut = await Opened(Light(on: false), api);

        var act = () => sut.ToggleDeviceAsync(Id);

        await act.Should().NotThrowAsync();
        StateOf(sut.AllDevices.Single(), "light.isOn").Should().BeFalse();
        sut.ToggleNotice.Should().Be("Could not switch Device.");
    }

    [Fact]
    public async Task Any_other_request_failure_puts_the_tile_back_without_throwing()
    {
        var api = new FakeReeveApiClient { SendCanonicalCommandHandler = (_, _, _) => throw new HttpRequestException("no route") };
        var sut = await Opened(Light(on: false), api);

        var act = () => sut.ToggleDeviceAsync(Id);

        await act.Should().NotThrowAsync();
        StateOf(sut.AllDevices.Single(), "light.isOn").Should().BeFalse();
        sut.HasToggleNotice.Should().BeTrue();
    }

    [Fact]
    public async Task A_command_the_plugin_did_not_carry_out_says_could_not_switch_not_the_plugin_text()
    {
        var api = new FakeReeveApiClient
        {
            SendCanonicalCommandHandler = (_, _, _) => throw new ApiException(502, "VirtualDevices 'set' command was not delivered (outcome=NoSession)", "device.command.failed"),
        };
        var sut = await Opened(Light(on: false), api);

        await sut.ToggleDeviceAsync(Id);

        StateOf(sut.AllDevices.Single(), "light.isOn").Should().BeFalse();
        sut.ToggleNotice.Should().Be("Could not switch Device.");
    }

    [Fact]
    public async Task An_answer_that_names_a_failure_puts_the_tile_back_and_says_so()
    {
        var api = new FakeReeveApiClient
        {
            SendCanonicalCommandHandler = (id, _, _) => Task.FromResult(new DeviceCommandResponse(Guid.NewGuid(), id, "set", "Failed", "device busy", Now, Now)),
        };
        var sut = await Opened(Light(on: false), api);

        await sut.ToggleDeviceAsync(Id);

        StateOf(sut.AllDevices.Single(), "light.isOn").Should().BeFalse();
        sut.ToggleNotice.Should().Be("Could not switch Device.");
    }

    [Fact]
    public async Task A_write_that_committed_but_was_not_confirmed_everywhere_stays_on_the_tile()
    {
        var api = new FakeReeveApiClient
        {
            SendCanonicalCommandHandler = (_, _, _) => throw new WriteUnconfirmedException(),
            DeviceHandler = (_, _) => throw new HttpRequestException("read failed"),
        };
        var sut = await Opened(Light(on: false), api);

        await sut.ToggleDeviceAsync(Id);

        StateOf(sut.AllDevices.Single(), "light.isOn").Should().BeTrue();
        sut.ToggleNotice.Should().Be(WriteOutcomeHandler.UnconfirmedNotice);
    }

    [Fact]
    public async Task A_refusal_is_still_taken_back_after_an_availability_push_landed_during_the_request()
    {
        var updates = new FakeDeviceUpdatesClient();
        var release = new TaskCompletionSource();
        var api = new FakeReeveApiClient
        {
            SendCanonicalCommandHandler = async (_, _, _) =>
            {
                await release.Task;
                throw new WriteRefusedException();
            },
        };
        var sut = await Opened(Light(on: false), api, updates);

        var tap = sut.ToggleDeviceAsync(Id);
        updates.RaiseDeviceAvailabilityChanged(new DeviceAvailabilityChangedEvent(Id, "online", Now.AddSeconds(1)));
        release.SetResult();
        await tap;

        StateOf(sut.AllDevices.Single(), "light.isOn").Should().BeFalse();
    }

    [Fact]
    public async Task A_state_push_that_landed_during_a_refused_request_is_not_overwritten_by_the_rollback()
    {
        var updates = new FakeDeviceUpdatesClient();
        var release = new TaskCompletionSource();
        var api = new FakeReeveApiClient
        {
            SendCanonicalCommandHandler = async (_, _, _) =>
            {
                await release.Task;
                throw new WriteRefusedException();
            },
            DeviceHandler = (_, _) => throw new HttpRequestException("read failed"),
        };
        var sut = await Opened(Light(on: false), api, updates);

        var tap = sut.ToggleDeviceAsync(Id);
        var pushed = new Dictionary<string, CanonicalCapabilityStateValue?> { ["light.isOn"] = On(true) };
        updates.RaiseDeviceStateChanged(new DeviceStateChangedEvent(Id, null, Now.AddSeconds(1), Now.AddSeconds(1), "fresh", "Light", null, pushed));
        release.SetResult();
        await tap;

        StateOf(sut.AllDevices.Single(), "light.isOn").Should().BeTrue("the push is newer than the echo");
    }

    [Fact]
    public async Task After_an_accepted_command_the_tile_shows_what_the_device_reports_when_the_push_never_came()
    {
        var api = new FakeReeveApiClient
        {
            SendCanonicalCommandHandler = (id, _, _) => Task.FromResult(Accepted(id)),
            DeviceHandler = (_, _) => Task.FromResult(Read(Light(on: false))),
        };
        var sut = await Opened(Light(on: false), api);

        await sut.ToggleDeviceAsync(Id);

        StateOf(sut.AllDevices.Single(), "light.isOn").Should().BeFalse("the device never acted, so the echo is corrected");
    }

    [Fact]
    public async Task A_failed_re_read_leaves_the_accepted_state_on_the_tile()
    {
        var api = new FakeReeveApiClient
        {
            SendCanonicalCommandHandler = (id, _, _) => Task.FromResult(Accepted(id)),
            DeviceHandler = (_, _) => throw new HttpRequestException("read failed"),
        };
        var sut = await Opened(Light(on: false), api);

        await sut.ToggleDeviceAsync(Id);

        StateOf(sut.AllDevices.Single(), "light.isOn").Should().BeTrue();
    }

    [Fact]
    public async Task A_device_without_a_usable_switch_sends_nothing()
    {
        var sent = 0;
        var devices = new[]
        {
            Light(on: false, controllable: false),
            Scalar("light", DeviceType.Light, "light.isOn", on: null),
            Gangs(gangs: [(true, false), (false, true)]),
            WithQuickAction(Light(on: false), "none"),
        };
        foreach (var device in devices)
        {
            var api = new FakeReeveApiClient
            {
                SendCanonicalCommandHandler = (id, _, _) =>
                {
                    sent++;
                    return Task.FromResult(Accepted(id));
                },
            };
            var sut = await Opened(device, api);

            await sut.ToggleDeviceAsync(Id);
        }

        sent.Should().Be(0);
    }

    [Fact]
    public async Task A_push_that_lands_while_the_device_is_re_read_wins_over_the_read()
    {
        var updates = new FakeDeviceUpdatesClient();
        var readRelease = new TaskCompletionSource();
        var api = new FakeReeveApiClient
        {
            SendCanonicalCommandHandler = (id, _, _) => Task.FromResult(Accepted(id)),
            DeviceHandler = async (_, _) =>
            {
                await readRelease.Task;
                return Read(Light(on: false));
            },
        };
        var sut = await Opened(Light(on: false), api, updates);

        var tap = sut.ToggleDeviceAsync(Id);
        var pushed = new Dictionary<string, CanonicalCapabilityStateValue?> { ["light.isOn"] = On(true) };
        updates.RaiseDeviceStateChanged(new DeviceStateChangedEvent(Id, null, Now.AddSeconds(9), Now.AddSeconds(9), "fresh", "Light", null, pushed));
        readRelease.SetResult();
        await tap;

        StateOf(sut.AllDevices.Single(), "light.isOn").Should().BeTrue("the push landed after the read started");
    }

    [Fact]
    public async Task A_newer_tap_during_the_re_read_discards_the_older_read()
    {
        var readRelease = new TaskCompletionSource();
        var reads = 0;
        var api = new FakeReeveApiClient
        {
            SendCanonicalCommandHandler = (id, _, _) => Task.FromResult(Accepted(id)),
            DeviceHandler = async (_, _) =>
            {
                if (Interlocked.Increment(ref reads) == 1)
                {
                    await readRelease.Task;
                    return Read(Light(on: false));
                }

                throw new HttpRequestException("later reads fail");
            },
        };
        var sut = await Opened(Light(on: false), api);

        var first = sut.ToggleDeviceAsync(Id);
        await sut.ToggleDeviceAsync(Id);
        await sut.ToggleDeviceAsync(Id);
        readRelease.SetResult();
        await first;

        StateOf(sut.AllDevices.Single(), "light.isOn").Should().BeTrue("the stale first read must not overwrite the last tap");
    }

    [Fact]
    public async Task Two_refused_taps_that_settle_oldest_first_end_at_the_state_the_device_had()
    {
        var release1 = new TaskCompletionSource();
        var release2 = new TaskCompletionSource();
        var sends = 0;
        var api = new FakeReeveApiClient
        {
            SendCanonicalCommandHandler = async (_, _, _) =>
            {
                await (Interlocked.Increment(ref sends) == 1 ? release1.Task : release2.Task);
                throw new WriteRefusedException();
            },
            DeviceHandler = (_, _) => throw new HttpRequestException("read failed"),
        };
        var sut = await Opened(Light(on: false), api);

        var tap1 = sut.ToggleDeviceAsync(Id);
        var tap2 = sut.ToggleDeviceAsync(Id);
        release1.SetResult();
        await tap1;
        release2.SetResult();
        await tap2;

        StateOf(sut.AllDevices.Single(), "light.isOn").Should().BeFalse("both commands were refused");
    }

    [Fact]
    public async Task Two_refused_taps_that_settle_newest_first_end_at_the_state_the_device_had()
    {
        var release1 = new TaskCompletionSource();
        var release2 = new TaskCompletionSource();
        var sends = 0;
        var api = new FakeReeveApiClient
        {
            SendCanonicalCommandHandler = async (_, _, _) =>
            {
                await (Interlocked.Increment(ref sends) == 1 ? release1.Task : release2.Task);
                throw new WriteRefusedException();
            },
            DeviceHandler = (_, _) => throw new HttpRequestException("read failed"),
        };
        var sut = await Opened(Light(on: false), api);

        var tap1 = sut.ToggleDeviceAsync(Id);
        var tap2 = sut.ToggleDeviceAsync(Id);
        release2.SetResult();
        await tap2;
        StateOf(sut.AllDevices.Single(), "light.isOn").Should().BeTrue("the first tap is still pending");
        release1.SetResult();
        await tap1;

        StateOf(sut.AllDevices.Single(), "light.isOn").Should().BeFalse("both commands were refused");
    }

    [Fact]
    public async Task A_refused_tap_does_not_undo_an_earlier_tap_that_landed()
    {
        var release2 = new TaskCompletionSource();
        var sends = 0;
        var api = new FakeReeveApiClient
        {
            SendCanonicalCommandHandler = async (id, _, _) =>
            {
                if (Interlocked.Increment(ref sends) == 1)
                {
                    return Accepted(id);
                }

                await release2.Task;
                throw new WriteRefusedException();
            },
            DeviceHandler = (_, _) => throw new HttpRequestException("read failed"),
        };
        var sut = await Opened(Light(on: false), api);

        await sut.ToggleDeviceAsync(Id);
        var tap2 = sut.ToggleDeviceAsync(Id);
        release2.SetResult();
        await tap2;

        StateOf(sut.AllDevices.Single(), "light.isOn").Should().BeTrue("only the refused second tap goes back");
    }

    [Fact]
    public void A_chosen_level_key_draws_no_switch_and_an_automatic_level_blocks_grouping()
    {
        var light = Device(
            "light",
            DeviceType.Light,
            [
                new CapabilityAvailability("light.brightness", CapabilityKind.Number, true, "Level", Min: 0, Max: 100),
                new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, true, "Power"),
            ],
            new() { ["light.isOn"] = On(true) });

        TileToggle.Resolve(WithQuickAction(light, "light.brightness")).Should().BeNull();
        TileToggle.Resolve(WithQuickAction(light, "auto"))!.Keys.Should().Equal("light.isOn");
    }

    [Fact]
    public async Task A_refusal_and_an_unconfirmed_write_differ_in_message_and_tone()
    {
        var refused = await Opened(Light(on: false), new FakeReeveApiClient { SendCanonicalCommandHandler = (_, _, _) => throw new WriteRefusedException() });
        var unconfirmed = await Opened(
            Light(on: false),
            new FakeReeveApiClient
            {
                SendCanonicalCommandHandler = (_, _, _) => throw new WriteUnconfirmedException(),
                DeviceHandler = (_, _) => throw new HttpRequestException("read failed"),
            });

        await refused.ToggleDeviceAsync(Id);
        await unconfirmed.ToggleDeviceAsync(Id);

        refused.ToggleNoticeTone.Should().Be(TileTone.Err, "the tile went back");
        unconfirmed.ToggleNoticeTone.Should().Be(TileTone.Warn, "the tile kept the write");
        refused.ToggleNotice.Should().NotBe(unconfirmed.ToggleNotice);
    }
}
