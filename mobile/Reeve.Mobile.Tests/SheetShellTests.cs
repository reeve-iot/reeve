using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Models;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.ViewModels;
using Reeve.Mobile.Core.ViewModels.Controls;

namespace Reeve.Mobile.Tests;

public sealed class SheetShellTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 30, 12, 0, 0, TimeSpan.Zero);

    private static TypedDeviceDetailResponse TwoChannelSwitch(IReadOnlyList<string>? labels = null, params int[] on) =>
        TestData.CreateSwitchDeviceDetail(Guid.NewGuid(), 2, labels ?? ["Left", "Right"], on.ToHashSet());

    private static TypedDeviceDetailResponse LightOn() =>
        TestData.CreateDeviceDetail(Guid.NewGuid()) with
        {
            CanonicalState = new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.OrdinalIgnoreCase)
            {
                ["light.isOn"] = new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: true),
                ["light.brightness"] = new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: 40),
            },
        };

    [Fact]
    public void A_light_that_is_on_reads_room_and_state_in_amber()
    {
        var header = DeviceSheetHeader.From(LightOn(), Now);

        header.Subtitle.Should().Be($"Kitchen · On · 40{CanonicalValueFormatter.SymbolSpace}%");
        header.IconKey.Should().Be("IconLight");
        header.Tone.Should().Be(TileTone.Warn);
        header.OnTone.Should().Be(TileTone.Warn);
    }

    [Fact]
    public void A_two_channel_switch_reads_both_on_and_wears_green()
    {
        var header = DeviceSheetHeader.From(TwoChannelSwitch(labels: null, 0, 1), Now);

        header.Subtitle.Should().Be("Hallway · Both on");
        header.Tone.Should().Be(TileTone.Ok);
        header.OnTone.Should().Be(TileTone.Ok);
    }

    [Fact]
    public void Half_the_channels_on_reads_how_many()
    {
        DeviceSheetHeader.From(TwoChannelSwitch(labels: null, 1), Now).StatusLine.Should().Be("1 of 2 on");
    }

    [Fact]
    public void An_orphaned_device_reads_offline_in_the_header()
    {
        var orphaned = TwoChannelSwitch(labels: null, 0, 1) with { Availability = "Orphaned", LastSeenAtUtc = Now.AddHours(-3), CapturedAtUtc = null };

        var header = DeviceSheetHeader.From(orphaned, Now);

        header.IsOffline.Should().BeTrue();
        header.Tone.Should().Be(TileTone.None);
        header.Subtitle.Should().Be("Hallway · Offline · 3 h ago");
    }

    [Fact]
    public void A_device_out_of_reach_says_so_and_wears_no_tone()
    {
        var offline = TwoChannelSwitch(labels: null, 0, 1) with { Availability = "Offline", LastSeenAtUtc = Now.AddHours(-3), CapturedAtUtc = null };

        var header = DeviceSheetHeader.From(offline, Now);

        header.IsOffline.Should().BeTrue();
        header.Tone.Should().Be(TileTone.None);
        header.Subtitle.Should().Be("Hallway · Offline · 3 h ago");
    }

    [Fact]
    public void A_view_only_account_is_told_in_the_header_and_nowhere_else()
    {
        var header = DeviceSheetHeader.From(TestData.CreateDeviceDetail(Guid.NewGuid(), canControl: false), Now);

        header.ViewOnly.Should().BeTrue();
        header.Subtitle.Should().EndWith("View only");
        DeviceSheetHeader.From(TestData.CreateDeviceDetail(Guid.NewGuid()), Now).Subtitle.Should().NotContain("View only");
    }

    [Fact]
    public void A_device_in_no_room_has_no_room_clause_and_no_room_link()
    {
        var header = DeviceSheetHeader.From(LightOn() with { RoomId = null, RoomName = null }, Now);

        header.Subtitle.Should().Be($"On · 40{CanonicalValueFormatter.SymbolSpace}%");
        header.HasRoom.Should().BeFalse();
        header.RoomValue.Should().Be("Not in a room");
        header.RestOfRoomText.Should().BeEmpty();
    }

    [Fact]
    public void A_device_in_a_room_names_it_and_links_to_the_rest_of_it()
    {
        var header = DeviceSheetHeader.From(LightOn(), Now);

        header.HasRoom.Should().BeTrue();
        header.RoomValue.Should().Be("Kitchen");
        header.RestOfRoomText.Should().Be("Rest of Kitchen");
    }

    private static TypedDeviceDetailResponse Presenting(TypedDeviceDetailResponse detail, BasicTilePresentation presents) =>
        detail with
        {
            BasicTilePreferences = new BasicTilePreferencesDto("auto", BasicTileStateLineDto.Auto, BasicTileVisibility.Auto) { PresentsAs = presents },
        };

    [Fact]
    public void A_switch_the_household_presents_as_a_light_reads_as_a_light_in_the_sheet_as_on_its_tile()
    {
        var header = DeviceSheetHeader.From(Presenting(TwoChannelSwitch(labels: null, 0, 1), BasicTilePresentation.Light), Now);

        header.Category.Should().Be(DeviceCategory.Light);
        header.IconKey.Should().Be("IconLight");
        header.Tone.Should().Be(TileTone.Warn);
        header.OnTone.Should().Be(TileTone.Warn, "the channel tiles wear the light's amber");
    }

    [Fact]
    public void A_switch_presented_as_auto_or_with_no_preference_stays_a_switch_in_the_sheet()
    {
        var auto = DeviceSheetHeader.From(Presenting(TwoChannelSwitch(labels: null, 0, 1), BasicTilePresentation.Auto), Now);
        var unset = DeviceSheetHeader.From(TwoChannelSwitch(labels: null, 0, 1), Now);

        foreach (var header in new[] { auto, unset })
        {
            header.Category.Should().Be(DeviceCategory.Switch);
            header.IconKey.Should().Be("IconSwitch");
            header.OnTone.Should().Be(TileTone.Ok);
        }
    }

    [Fact]
    public void A_silent_device_reads_unavailable_in_the_sheet_header_and_a_quiet_flag_leaves_it_live()
    {
        var detail = LightOn();

        var silent = DeviceSheetHeader.From(detail, Now, silent: true);
        silent.IsOffline.Should().BeTrue();
        silent.Tone.Should().Be(TileTone.None);
        silent.StatusLine.Should().StartWith("Unavailable");

        var live = DeviceSheetHeader.From(detail, Now, silent: false);
        live.IsOffline.Should().BeFalse();
        live.Tone.Should().Be(TileTone.Warn);
        DeviceSheetHeader.From(detail, Now).IsOffline.Should().BeFalse("a sheet with no listed summary reads live");
    }

    private static async Task<DeviceDetailViewModel> OpenedFrom(
        TypedDeviceDetailResponse detail, FakeDeviceUpdatesClient updates, DashboardSnapshot? listed)
    {
        var sut = new DeviceDetailViewModel(
            new FakeReeveApiClient { DeviceHandler = (_, _) => Task.FromResult(detail) },
            new FakeOfflineCacheStore { Dashboard = listed },
            new FakeNavigator(),
            updates,
            new FixedViewMode(ViewMode.Basic));
        await sut.LoadAsync(detail.Id);
        return sut;
    }

    private static DashboardSnapshot Listing(TypedDeviceDetailResponse detail, bool silent) =>
        new([], [detail.ToSummary(silent)], Now);

    [Fact]
    public async Task A_sheet_opened_for_a_device_the_list_calls_silent_says_unavailable_and_one_the_list_does_not_says_live()
    {
        var detail = LightOn();

        (await OpenedFrom(detail, new FakeDeviceUpdatesClient(), Listing(detail, silent: true))).Header!.IsOffline.Should().BeTrue();
        (await OpenedFrom(detail, new FakeDeviceUpdatesClient(), Listing(detail, silent: false))).Header!.IsOffline.Should().BeFalse();
        (await OpenedFrom(detail, new FakeDeviceUpdatesClient(), listed: null)).Header!.IsOffline.Should().BeFalse("no listed summary: the detail is all there is");
    }

    [Fact]
    public async Task A_state_push_that_says_silent_updates_the_open_sheet_and_one_that_does_not_say_keeps_it()
    {
        var detail = LightOn();
        var updates = new FakeDeviceUpdatesClient();
        var sut = await OpenedFrom(detail, updates, Listing(detail, silent: false));
        var frame = new DeviceStateChangedEvent(detail.Id, null, Now, Now, "fresh", "Light", detail.AvailabilityDescriptor, detail.CanonicalState);

        updates.RaiseDeviceStateChanged(frame with { Silent = true });
        sut.Header!.IsOffline.Should().BeTrue();

        updates.RaiseDeviceStateChanged(frame with { CapturedAtUtc = Now.AddMinutes(1) });
        sut.Header!.IsOffline.Should().BeTrue("a frame that does not say keeps the verdict");

        updates.RaiseDeviceStateChanged(frame with { Silent = false, CapturedAtUtc = Now.AddMinutes(2) });
        sut.Header!.IsOffline.Should().BeFalse();
    }

    [Fact]
    public void Declared_names_stand()
    {
        ChannelNaming.Resolve(["Left", "Right"]).Select(n => n.Text).Should().Equal("Left", "Right");
        ChannelNaming.Resolve(["Left", "Right"]).Should().NotBeEmpty().And.OnlyContain(n => !n.IsFallback);
    }

    [Fact]
    public void A_blank_or_state_label_reads_by_position_and_a_declared_one_is_kept()
    {
        var names = ChannelNaming.Resolve(["Lampki balkon", "", "State"]);

        names.Select(n => n.Text).Should().Equal("Lampki balkon", "Channel 2", "Channel 3");
        names.Select(n => n.IsFallback).Should().Equal(false, true, true);
    }

    [Theory]
    [InlineData("State")]
    [InlineData("state")]
    [InlineData("  STATE ")]
    [InlineData("Channel")]
    [InlineData("Gang")]
    [InlineData("ch")]
    [InlineData("State 1")]
    [InlineData("State L2")]
    [InlineData("State_2")]
    [InlineData("state-l3")]
    [InlineData("stateL2")]
    [InlineData("  ")]
    [InlineData(null)]
    public void A_blank_or_generic_driver_name_reads_by_position(string? declared)
    {
        var names = ChannelNaming.Resolve(["Ceiling", declared]);

        names[1].Text.Should().Be("Channel 2");
        names[1].IsFallback.Should().BeTrue();
        names[0].IsFallback.Should().BeFalse();
    }

    [Theory]
    [InlineData("Stateroom")]
    [InlineData("State of charge")]
    [InlineData("Switch")]
    [InlineData("Switch 3")]
    [InlineData("Relay 2")]
    [InlineData("Channel 7")]
    [InlineData("Gang 2 hallway")]
    [InlineData("CH1")]
    [InlineData("Ch1 lamp")]
    [InlineData("Output")]
    [InlineData("Socket 2")]
    [InlineData("Lampki balkon")]
    public void A_name_a_person_may_have_typed_is_kept_as_declared(string declared)
    {
        var names = ChannelNaming.Resolve(["Ceiling", declared]);

        names[1].Text.Should().Be(declared);
        names[1].IsFallback.Should().BeFalse();
    }

    [Fact]
    public void Driver_state_tokens_give_way_to_the_position_but_a_person_set_name_beside_them_stays()
    {
        ChannelNaming.Resolve(["State L1", "State L2"]).Select(n => n.Text).Should().Equal("Channel 1", "Channel 2");
        ChannelNaming.Resolve(["Porch", "State L2"]).Select(n => n.Text).Should().Equal("Porch", "Channel 2");
        ChannelNaming.Resolve(["Switch 0", "Switch 1"]).Select(n => n.Text).Should().Equal("Switch 0", "Switch 1");
    }

    [Fact]
    public void A_repeated_name_is_qualified_by_position_and_is_still_the_devices_own()
    {
        var names = ChannelNaming.Resolve(["Lamp", "Lamp", "Door"]);

        names.Select(n => n.Text).Should().Equal("Lamp 1", "Lamp 2", "Door");
        names.Should().NotBeEmpty().And.OnlyContain(n => !n.IsFallback);
    }

    [Fact]
    public void Names_that_differ_only_in_case_are_not_repeats()
    {
        ChannelNaming.Resolve(["Lamp", "lamp"]).Select(n => n.Text).Should().Equal("Lamp", "lamp");
    }

    [Fact]
    public void A_channel_row_knows_whether_it_fell_back()
    {
        var named = DeviceControlRowBuilder.Build(TwoChannelSwitch(["Left", "Right"]), true, _ => Task.CompletedTask);
        var repeated = DeviceControlRowBuilder.Build(TwoChannelSwitch(["Lamp", "Lamp"]), true, _ => Task.CompletedTask);
        var unnamed = DeviceControlRowBuilder.Build(TwoChannelSwitch(["State", "State"]), true, _ => Task.CompletedTask);

        named.Controls.OfType<ChannelControlRow>().Single().HasFallbackNames.Should().BeFalse();
        repeated.Controls.OfType<ChannelControlRow>().Single().HasFallbackNames.Should().BeFalse();
        unnamed.Controls.OfType<ChannelControlRow>().Single().HasFallbackNames.Should().BeTrue();
    }

    [Fact]
    public void The_android_control_tiles_name_gangs_the_way_the_sheet_does()
    {
        var detail = TwoChannelSwitch(["State", "State"]);

        var gangs = DeviceControlGangs.Resolve(
            detail.Id, detail.DeviceType, detail.FriendlyName, detail.RoomName, detail.AvailabilityDescriptor, detail.CanonicalState);

        gangs.Select(gang => gang.Title).Should().Equal("Channel 1", "Channel 2");
    }

    [Theory]
    [InlineData(1, "Turn off")]
    [InlineData(2, "Turn both off")]
    [InlineData(3, "Turn all off")]
    [InlineData(6, "Turn all off")]
    public void The_turn_off_button_counts_the_channels(int channels, string expected)
    {
        ChannelSheetCopy.TurnOffText(channels).Should().Be(expected);
    }

    [Fact]
    public void A_hint_appears_only_when_there_is_something_to_choose_between()
    {
        ChannelSheetCopy.Hint(0).Should().BeNull();
        ChannelSheetCopy.Hint(1).Should().BeNull();
        ChannelSheetCopy.Hint(2).Should().NotBeNullOrWhiteSpace();
        ChannelSheetCopy.Hint(5).Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void The_numbering_note_appears_only_when_something_was_numbered()
    {
        ChannelSheetCopy.NumberingNote(2, anyFallback: true).Should().NotBeNullOrWhiteSpace();
        ChannelSheetCopy.NumberingNote(2, anyFallback: false).Should().BeNull();
        ChannelSheetCopy.NumberingNote(1, anyFallback: true).Should().BeNull();
    }

    [Fact]
    public void The_bulk_button_counts_only_the_gangs_this_account_can_switch()
    {
        var controllable = DeviceControlRowBuilder.Build(TwoChannelSwitch(), true, _ => Task.CompletedTask);
        var viewOnly = DeviceControlRowBuilder.Build(TwoChannelSwitch(), false, _ => Task.CompletedTask);

        controllable.Controls.OfType<ChannelControlRow>().Single().ControllableGangCount.Should().Be(2);
        viewOnly.Controls.OfType<ChannelControlRow>().Single().ControllableGangCount.Should().Be(0);
    }

    private sealed class FixedViewMode(ViewMode mode) : IViewModeService
    {
        public ViewMode Current { get; private set; } = mode;

        public Task<ViewMode> RefreshAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);

        public Task<ViewMode> RefreshIfOlderThanAsync(TimeSpan maxAge, CancellationToken cancellationToken = default) =>
            Task.FromResult(Current);

        public void Observe(IReadOnlyDictionary<string, object?>? customProperties)
        {
        }

        public void Reset()
        {
        }
    }

    private static DeviceDetailViewModel Build(
        TypedDeviceDetailResponse detail,
        FakeNavigator? navigator = null,
        IFavouritesService? favourites = null,
        ViewMode mode = ViewMode.Basic) =>
        new(
            new FakeReeveApiClient { DeviceHandler = (_, _) => Task.FromResult(detail) },
            new FakeOfflineCacheStore(),
            navigator ?? new FakeNavigator(),
            new FakeDeviceUpdatesClient(),
            favourites: favourites,
            viewModeService: new FixedViewMode(mode));

    [Fact]
    public async Task Loading_a_device_shows_no_status_sentence_and_fills_the_header()
    {
        var detail = TwoChannelSwitch(["Left", "Right"], 0);
        var sut = Build(detail);

        await sut.LoadAsync(detail.Id);

        sut.StatusMessage.Should().BeEmpty("a loaded device has nothing to report about itself");
        sut.Header.Should().NotBeNull();
        sut.Header!.Subtitle.Should().Be("Hallway · 1 of 2 on");
    }

    [Fact]
    public async Task The_header_follows_a_state_push()
    {
        var detail = TwoChannelSwitch(["Left", "Right"], 0);
        var sut = Build(detail);
        await sut.LoadAsync(detail.Id);

        sut.Device = sut.Device! with
        {
            CanonicalState = new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.OrdinalIgnoreCase)
            {
                ["switch.channels[0].isOn"] = new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: true),
                ["switch.channels[1].isOn"] = new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: true),
            },
        };

        sut.Header!.StatusLine.Should().Be("Both on");
    }

    [Theory]
    [InlineData(ViewMode.Basic, false)]
    [InlineData(ViewMode.Advanced, true)]
    public async Task Advanced_mode_is_what_the_service_reports(ViewMode mode, bool expected)
    {
        var detail = TwoChannelSwitch();
        var sut = Build(detail, mode: mode);

        await sut.LoadAsync(detail.Id);

        sut.IsAdvancedMode.Should().Be(expected);
    }

    [Theory]
    [InlineData(ViewMode.Basic, 0)]
    [InlineData(ViewMode.Advanced, 1)]
    public async Task The_reading_overview_lists_diagnostics_only_in_Advanced(ViewMode mode, int expectedLinkLines)
    {
        var detail = TestData.CreateDeviceDetail(Guid.NewGuid()) with
        {
            AvailabilityDescriptor = new CapabilityAvailabilityDescriptor(DeviceType.Sensor,
            [
                new CapabilityAvailability("sensor.temperature", CapabilityKind.Number, Controllable: false, "Temperature", Unit: "celsius"),
                new CapabilityAvailability("sensor.linkQuality", CapabilityKind.Number, Controllable: false, "Link quality"),
            ]),
            CanonicalState = new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.OrdinalIgnoreCase)
            {
                ["sensor.temperature"] = new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: 21),
                ["sensor.linkQuality"] = new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: 120),
            },
        };
        var sut = Build(detail, mode: mode);

        await sut.LoadAsync(detail.Id);

        sut.ReadingOverview.Meta.Count(line => line.StartsWith("Link quality")).Should().Be(expectedLinkLines);
    }

    [Theory]
    [InlineData(new int[0], false, "Turn off")]
    [InlineData(new[] { 1 }, true, "Turn off")]
    [InlineData(new[] { 0, 1 }, true, "Turn both off")]
    public async Task The_bulk_button_shows_only_while_a_gang_is_on_and_counts_those(int[] on, bool shown, string words)
    {
        var detail = TwoChannelSwitch(["Left", "Right"], on);
        var sut = Build(detail);

        await sut.LoadAsync(detail.Id);

        sut.HasTurnAllOff.Should().Be(shown);
        sut.TurnAllOffText.Should().Be(words);
    }

    [Fact]
    public async Task The_bulk_button_leaves_out_critical_gangs_and_a_view_only_account_has_none()
    {
        var critical = TwoChannelSwitch(["Left", "Right"], 0, 1) with
        {
            AvailabilityDescriptor = new CapabilityAvailabilityDescriptor(DeviceType.Switch,
            [
                new CapabilityAvailability("switch.channels", CapabilityKind.Channel, Controllable: true, "Channels",
                    ChannelLabels: [new ChannelLabel(0, "Left"), new ChannelLabel(1, "Right")], IsCritical: true),
            ]),
        };
        var viewOnly = TestData.CreateSwitchDeviceDetail(Guid.NewGuid(), 2, ["Left", "Right"], new HashSet<int> { 0, 1 }, canControl: false);

        var withCritical = Build(critical);
        await withCritical.LoadAsync(critical.Id);
        var withoutAccess = Build(viewOnly);
        await withoutAccess.LoadAsync(viewOnly.Id);

        withCritical.TurnAllOffGangs.Should().BeEmpty();
        withoutAccess.TurnAllOffGangs.Should().BeEmpty();
    }

    [Fact]
    public async Task The_bulk_off_strip_names_the_button_and_counts_what_it_switched()
    {
        var detail = TwoChannelSwitch(["Left", "Right"], 0, 1);
        var strip = new RecordingChangeStripPresenter();
        var api = new FakeReeveApiClient
        {
            DeviceHandler = (_, _) => Task.FromResult(detail),
            SendCanonicalCommandHandler = (id, command, _) => Task.FromResult(
                new DeviceCommandResponse(Guid.NewGuid(), id, command.Values[0].Key, "Accepted", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)),
        };
        var sut = new DeviceDetailViewModel(
            api, new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(), new FixedViewMode(ViewMode.Basic), changeStrip: strip);
        await sut.LoadAsync(detail.Id);

        await sut.TurnAllOffCommand.ExecuteAsync(null);

        strip.Shown.Should().ContainSingle().Which.Message
            .Should().StartWith(ChannelSheetCopy.TurnOffText(2)).And.Contain("2 things changed");
    }

    [Fact]
    public async Task The_star_adds_a_device_that_is_not_a_favourite_and_removes_one_that_is()
    {
        var detail = TwoChannelSwitch();
        var favourites = new RecordingFavouritesService();
        var sut = Build(detail, favourites: favourites);
        await sut.LoadAsync(detail.Id);

        await sut.ToggleFavouriteCommand.ExecuteAsync(null);
        sut.IsFavourite.Should().BeTrue();

        await sut.ToggleFavouriteCommand.ExecuteAsync(null);
        sut.IsFavourite.Should().BeFalse();
        (favourites.AddCalls, favourites.RemoveCalls).Should().Be((1, 1));
    }

    [Fact]
    public async Task Rest_of_the_room_closes_the_sheet_and_shows_that_room_in_Devices()
    {
        var detail = TwoChannelSwitch();
        var navigator = new FakeNavigator();
        var sut = Build(detail, navigator);
        await sut.LoadAsync(detail.Id);

        await sut.OpenRoomCommand.ExecuteAsync(null);

        navigator.LastRoute.Should().Be("devices");
        navigator.LastRoomId.Should().Be(detail.RoomId);
    }

    [Fact]
    public async Task A_device_in_no_room_has_no_room_to_open()
    {
        var detail = TwoChannelSwitch() with { RoomId = null, RoomName = null };
        var navigator = new FakeNavigator();
        var sut = Build(detail, navigator);
        await sut.LoadAsync(detail.Id);

        await sut.OpenRoomCommand.ExecuteAsync(null);

        navigator.LastRoute.Should().NotBe("devices");
    }
}
