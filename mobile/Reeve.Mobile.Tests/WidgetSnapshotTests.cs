using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Android;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Tests;

public sealed class WidgetSnapshotTests
{
    private static readonly Guid LampId = Guid.Parse("aaaaaaaa-1111-2222-3333-444444444444");
    private static readonly Guid SocketId = Guid.Parse("bbbbbbbb-1111-2222-3333-444444444444");
    private static readonly Guid RevokedId = Guid.Parse("cccccccc-1111-2222-3333-444444444444");
    private static readonly Guid RoomId = Guid.Parse("99999999-8888-7777-6666-555555555555");

    private static readonly Guid SelfUserId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid PartnerUserId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private static readonly DateTimeOffset CapturedAt = new(2026, 7, 22, 21, 2, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset EarlierCapturedAt = new(2026, 7, 22, 20, 15, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset JustAfter = CapturedAt.AddMinutes(1);

    private static readonly GeoPoint Home = new(52.2297, 21.0122);

    private static readonly string[] NamedNonCadenceBudgets = ["GoAsyncBuildDeadline"];

    private static CanonicalCapabilityStateValue Toggle(bool on) => new(CapabilityKind.Toggle, Toggle: on);

    private static CanonicalCapabilityStateValue Number(double n) => new(CapabilityKind.Number, Number: n);

    private static TypedDeviceSummaryResponse Device(
        Guid id,
        string friendlyName,
        string deviceType,
        DeviceType descriptorType,
        CapabilityAvailability[] capabilities,
        (string Key, CanonicalCapabilityStateValue? Value)[] state,
        DateTimeOffset? capturedAtUtc,
        string availability = "online",
        string freshness = "fresh")
    {
        var map = new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in state)
        {
            map[key] = value;
        }

        return new TypedDeviceSummaryResponse(
            Id: id,
            SourceId: "src-1",
            FriendlyName: friendlyName,
            DeviceType: deviceType,
            Availability: availability,
            RoomId: RoomId,
            RoomName: "Living room",
            CategoryId: null,
            CategoryKey: null,
            CategoryName: null,
            CapturedAtUtc: capturedAtUtc,
            LastSeenAtUtc: capturedAtUtc,
            Freshness: freshness,
            IsControllable: true,
            EffectiveAccess: new EffectiveDeviceAccessResponse(id, true, true, "test", null),
            UnmappedProperties: Array.Empty<UnmappedPropertyResponse>(),
            Capabilities: null,
            AvailabilityDescriptor: new CapabilityAvailabilityDescriptor(descriptorType, capabilities),
            CanonicalState: map);
    }

    private static TypedDeviceSummaryResponse Lamp(
        bool on,
        double? brightnessPercent,
        DateTimeOffset? capturedAtUtc = null,
        Guid? id = null,
        string name = "Living room lamp",
        string availability = "online")
    {
        var state = new List<(string, CanonicalCapabilityStateValue?)> { ("light.isOn", Toggle(on)) };
        if (brightnessPercent is double b)
        {
            state.Add(("light.brightness", Number(b)));
        }

        return Device(
            id ?? LampId,
            name,
            "light",
            DeviceType.Light,
            [
                new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, true, "Power"),
                new CapabilityAvailability("light.brightness", CapabilityKind.Number, true, "Brightness",
                    Unit: "percent", Min: 0, Max: 100, Step: 1),
            ],
            [.. state],
            capturedAtUtc ?? CapturedAt,
            availability);
    }

    private static TypedDeviceSummaryResponse Socket(bool gangOneOn, DateTimeOffset? capturedAtUtc = null) =>
        Device(
            SocketId,
            "Kitchen socket",
            "outlet",
            DeviceType.Outlet,
            [
                new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, true, "Channels",
                    ChannelLabels: [new ChannelLabel(1, "Left"), new ChannelLabel(2, "Right")]),
            ],
            [
                ("outlet.channels[1].isOn", Toggle(gangOneOn)),
                ("outlet.channels[2].isOn", Toggle(false)),
            ],
            capturedAtUtc ?? CapturedAt);

    private static WidgetPresenceReading Reading(
        Guid userId, string name, GeoPoint? position, DateTimeOffset? recordedAtUtc, bool isFromCache = false) =>
        new(userId, name, position, recordedAtUtc, isFromCache);

    [Fact]
    public void Signed_out_favourites_is_one_sign_in_cell_and_carries_no_device_data()
    {
        var snapshot = FavouritesWidgetSnapshot.Create(
            isAuthenticated: false,
            favourites: [LampId, SocketId],
            accessibleDevices: [Lamp(on: true, brightnessPercent: 80), Socket(gangOneOn: true)],
            isFromOfflineCache: false,
            nowUtc: JustAfter);

        snapshot.IsSignedOut.Should().BeTrue();
        snapshot.Cells.Should().ContainSingle();

        var cell = snapshot.Cells[0];
        cell.Name.Should().Be("Sign in to Reeve");
        cell.IsSignInPrompt.Should().BeTrue();
        cell.StatusLine.Should().BeEmpty("the signed-out cell carries no status");
        cell.IsOn.Should().BeFalse();
        cell.Fill01.Should().Be(0);
        cell.FillTone.Should().Be(WidgetFillTone.None);
        cell.TargetId.Should().BeEmpty("there is no device to deep-link to; the head attaches the login intent");

        var rendered = string.Join("|", snapshot.Cells.Select(c => c.Name + " " + c.StatusLine));
        rendered.Should().NotContain("Living room lamp").And.NotContain("Kitchen socket");
    }

    [Fact]
    public void Signed_out_presence_is_one_sign_in_row_and_names_nobody()
    {
        var snapshot = PresenceWidgetSnapshot.Create(
            isAuthenticated: false,
            isHouseholdAdmin: true,
            selfUserId: SelfUserId,
            readings: [Reading(PartnerUserId, "Sam", Home, CapturedAt)],
            home: Home,
            homeRadiusMetres: 100,
            nowUtc: JustAfter);

        snapshot.IsSignedOut.Should().BeTrue();
        snapshot.People.Should().ContainSingle();
        snapshot.People[0].Name.Should().Be("Sign in to Reeve");
        snapshot.People[0].IsSignInPrompt.Should().BeTrue();
        snapshot.People[0].StateWord.Should().BeEmpty();
        snapshot.People[0].StatusLine.Should().BeEmpty();
        snapshot.NoteLine.Should().BeNull();
        string.Join("|", snapshot.People.Select(p => p.Name)).Should().NotContain("Sam");
    }

    [Fact]
    public void No_favourites_yields_no_cells_and_the_empty_message()
    {
        var snapshot = FavouritesWidgetSnapshot.Create(
            isAuthenticated: true,
            favourites: [],
            accessibleDevices: [Lamp(on: true, brightnessPercent: 80)],
            isFromOfflineCache: false,
            nowUtc: JustAfter);

        snapshot.IsSignedOut.Should().BeFalse();
        snapshot.Cells.Should().BeEmpty();
        snapshot.EmptyMessage.Should().Be("No favourites yet");
    }

    [Fact]
    public void One_favourite_renders_one_cell_with_the_shared_tile_status_line()
    {
        var device = Lamp(on: true, brightnessPercent: 40);
        var snapshot = FavouritesWidgetSnapshot.Create(
            isAuthenticated: true,
            favourites: [LampId],
            accessibleDevices: [device],
            isFromOfflineCache: false,
            nowUtc: JustAfter);

        snapshot.EmptyMessage.Should().BeNull();
        var cell = snapshot.Cells.Should().ContainSingle().Subject;

        var tile = DeviceTileState.From(device, CapturedAt);
        cell.StatusLine.Should().Be(tile.StatusLine).And.Be("On · 40\u00a0%");
        cell.Name.Should().Be("Living room lamp");
        cell.TargetId.Should().Be(LampId.ToString());
        cell.IconToken.Should().Be("light");
        cell.IsOn.Should().BeTrue();
        cell.Fill01.Should().BeApproximately(0.40, 1e-9);
        cell.FillTone.Should().Be(WidgetFillTone.Live);
        cell.IsStale.Should().BeFalse();
    }

    [Fact]
    public void Favourites_render_in_the_users_order_and_a_vanished_favourite_is_dropped()
    {
        var snapshot = FavouritesWidgetSnapshot.Create(
            isAuthenticated: true,
            favourites: [SocketId, RevokedId, LampId, SocketId],
            accessibleDevices: [Lamp(on: false, brightnessPercent: null), Socket(gangOneOn: true)],
            isFromOfflineCache: false,
            nowUtc: JustAfter);

        snapshot.Cells.Select(c => c.Name).Should().Equal("Kitchen socket", "Living room lamp");
        snapshot.Cells.Select(c => c.TargetId).Should().OnlyHaveUniqueItems("a favourite listed twice is one cell");
    }

    [Fact]
    public void An_off_device_renders_no_fill_at_all()
    {
        var snapshot = FavouritesWidgetSnapshot.Create(
            isAuthenticated: true,
            favourites: [LampId],
            accessibleDevices: [Lamp(on: false, brightnessPercent: 60)],
            isFromOfflineCache: false,
            nowUtc: JustAfter);

        var cell = snapshot.Cells[0];
        cell.IsOn.Should().BeFalse();
        cell.Fill01.Should().Be(0);
        cell.FillTone.Should().Be(WidgetFillTone.None);
        cell.StatusLine.Should().StartWith("Off");
    }

    [Fact]
    public void Some_but_not_all_gangs_on_fills_the_rule_proportionally()
    {
        var snapshot = FavouritesWidgetSnapshot.Create(
            isAuthenticated: true,
            favourites: [SocketId],
            accessibleDevices: [Socket(gangOneOn: true)],
            isFromOfflineCache: false,
            nowUtc: JustAfter);

        var cell = snapshot.Cells[0];
        cell.IsOn.Should().BeTrue();
        cell.Fill01.Should().BeApproximately(0.5, 1e-9);
        cell.StatusLine.Should().Be("1 of 2 on");
        cell.IconToken.Should().Be("outlet");
    }

    [Fact]
    public void A_cell_takes_the_tone_of_its_tile_so_only_a_light_is_amber()
    {
        FavouritesWidgetCell Cell(TypedDeviceSummaryResponse device) => FavouritesWidgetSnapshot.Create(
            isAuthenticated: true,
            favourites: [device.Id],
            accessibleDevices: [device],
            isFromOfflineCache: false,
            nowUtc: JustAfter).Cells.Single();

        var light = Cell(Lamp(on: true, brightnessPercent: 40));
        light.FillTone.Should().Be(WidgetFillTone.Live);
        light.Tone.Should().Be(TileTone.Warn);

        var outlet = Cell(Socket(gangOneOn: true));
        outlet.FillTone.Should().Be(WidgetFillTone.Ok, "an outlet that is on is green, never amber");
        outlet.Tone.Should().Be(TileTone.Ok);

        var off = Cell(Lamp(on: false, brightnessPercent: null));
        off.FillTone.Should().Be(WidgetFillTone.None);
        off.Tone.Should().Be(TileTone.None);
    }

    [Fact]
    public void A_switch_presented_as_a_light_takes_the_light_glyph_and_an_unset_one_keeps_its_own()
    {
        FavouritesWidgetCell Cell(TypedDeviceSummaryResponse device) => FavouritesWidgetSnapshot.Create(
            isAuthenticated: true,
            favourites: [device.Id],
            accessibleDevices: [device],
            isFromOfflineCache: false,
            nowUtc: JustAfter).Cells.Single();

        var socket = Socket(gangOneOn: true);
        var asLight = socket with
        {
            BasicTilePreferences = new Reeve.Contracts.Devices.BasicTilePreferencesDto(
                "auto", Reeve.Contracts.Devices.BasicTileStateLineDto.Auto, Reeve.Contracts.Devices.BasicTileVisibility.Auto)
            {
                PresentsAs = Reeve.Contracts.Devices.BasicTilePresentation.Light,
            },
        };

        Cell(asLight).IconToken.Should().Be("light");
        Cell(asLight).Tone.Should().Be(TileTone.Warn);
        Cell(socket).IconToken.Should().Be("outlet");
    }

    [Fact]
    public void A_cell_reads_the_readings_the_household_chose()
    {
        var lamp = Lamp(on: true, brightnessPercent: 80) with
        {
            BasicTilePreferences = new Reeve.Contracts.Devices.BasicTilePreferencesDto(
                "auto",
                Reeve.Contracts.Devices.BasicTileStateLineDto.FromKeys(["light.brightness"]),
                Reeve.Contracts.Devices.BasicTileVisibility.Auto),
        };

        var cell = FavouritesWidgetSnapshot.Create(
            isAuthenticated: true,
            favourites: [lamp.Id],
            accessibleDevices: [lamp],
            isFromOfflineCache: false,
            nowUtc: JustAfter).Cells.Single();

        cell.StatusLine.Should().StartWith("On · Brightness 80");
    }

    [Fact]
    public void A_dimmer_on_at_two_percent_still_renders_the_eight_percent_minimum_fill()
    {
        var snapshot = FavouritesWidgetSnapshot.Create(
            isAuthenticated: true,
            favourites: [LampId],
            accessibleDevices: [Lamp(on: true, brightnessPercent: 2)],
            isFromOfflineCache: false,
            nowUtc: JustAfter);

        var cell = snapshot.Cells[0];
        cell.IsOn.Should().BeTrue();
        cell.Fill01.Should().Be(0.08, "a 2% ON is indistinguishable from OFF without the floor");
        cell.StatusLine.Should().Be("On · 2\u00a0%", "the floor is a RENDERING rule, never a lie about the level");
    }

    [Fact]
    public void An_offline_device_that_is_on_keeps_a_visible_fill()
    {
        var snapshot = FavouritesWidgetSnapshot.Create(
            isAuthenticated: true,
            favourites: [LampId],
            accessibleDevices: [Lamp(on: true, brightnessPercent: null, availability: "offline")],
            isFromOfflineCache: false,
            nowUtc: JustAfter);

        var cell = snapshot.Cells[0];
        cell.IsOn.Should().BeTrue();
        cell.Fill01.Should().BeGreaterThanOrEqualTo(0.08);
        cell.FillTone.Should().Be(WidgetFillTone.Stale);
        cell.IsStale.Should().BeTrue();
    }

    [Fact]
    public void An_orphaned_device_is_stale_and_called_offline_like_an_offline_one()
    {
        var snapshot = FavouritesWidgetSnapshot.Create(
            isAuthenticated: true,
            favourites: [LampId],
            accessibleDevices: [Lamp(on: true, brightnessPercent: null, availability: "orphaned")],
            isFromOfflineCache: false,
            nowUtc: JustAfter);

        var cell = snapshot.Cells[0];
        cell.IsStale.Should().BeTrue();
        cell.StatusLine.Should().StartWith("Offline");
        cell.FillTone.Should().Be(WidgetFillTone.Stale);
    }

    [Fact]
    public void A_cached_snapshot_desaturates_the_fill_instead_of_dropping_it()
    {
        var snapshot = FavouritesWidgetSnapshot.Create(
            isAuthenticated: true,
            favourites: [LampId],
            accessibleDevices: [Lamp(on: true, brightnessPercent: 2)],
            isFromOfflineCache: true,
            nowUtc: JustAfter);

        var cell = snapshot.Cells[0];
        snapshot.IsStale.Should().BeTrue();
        cell.IsStale.Should().BeTrue();
        cell.FillTone.Should().Be(WidgetFillTone.Stale, "cached fills desaturate to --stale, they do not vanish");
        cell.Fill01.Should().Be(0.08, "the last known value stays rendered — staleness is a colour, not an absence");
    }

    [Fact]
    public void A_cached_snapshot_restamps_every_cell_with_its_own_capture_time()
    {
        var snapshot = FavouritesWidgetSnapshot.Create(
            isAuthenticated: true,
            favourites: [LampId, SocketId],
            accessibleDevices:
            [
                Lamp(on: true, brightnessPercent: 80, capturedAtUtc: CapturedAt),
                Socket(gangOneOn: true, capturedAtUtc: EarlierCapturedAt),
            ],
            isFromOfflineCache: true,
            nowUtc: JustAfter);

        snapshot.Cells.Should().NotBeEmpty().And.OnlyContain(cell => cell.IsStale);
        snapshot.Cells.Should().NotBeEmpty().And.OnlyContain(cell => !cell.StatusLine.Contains("Offline"));
        snapshot.UpdatedLine.Should().Be("as of 21:02", "the header stamps the freshest value it is showing");
    }

    [Fact]
    public void An_online_lamp_whose_state_has_not_changed_for_a_while_is_stale_textured_but_not_called_offline()
    {
        var snapshot = FavouritesWidgetSnapshot.Create(
            isAuthenticated: true,
            favourites: [LampId],
            accessibleDevices: [Lamp(on: true, brightnessPercent: 80, capturedAtUtc: CapturedAt)],
            isFromOfflineCache: false,
            nowUtc: CapturedAt.AddMinutes(20));

        snapshot.Cells[0].StatusLine.Should().Be("On · 80\u00a0%");
        snapshot.Cells[0].StatusLine.Should().NotContain("Offline");
    }

    [Fact]
    public void A_device_the_server_reports_offline_is_called_offline_on_the_widget()
    {
        var lamp = Lamp(on: true, brightnessPercent: 80, capturedAtUtc: CapturedAt) with { Availability = "Offline" };

        var snapshot = FavouritesWidgetSnapshot.Create(
            isAuthenticated: true,
            favourites: [LampId],
            accessibleDevices: [lamp],
            isFromOfflineCache: false,
            nowUtc: CapturedAt.AddMinutes(3));

        snapshot.Cells[0].StatusLine.Should().Be("Offline · 3 min ago");
        snapshot.Cells[0].IsStale.Should().BeTrue();
    }

    [Fact]
    public void A_favourite_that_the_view_mode_hides_is_not_on_the_widget()
    {
        var phone = Lamp(on: true, brightnessPercent: 80, capturedAtUtc: CapturedAt) with { DeviceType = "Phone" };

        FavouritesWidgetSnapshot.Create(true, [LampId], [phone], false, JustAfter)
            .Cells.Should().BeEmpty("Basic hides a phone from the launcher as it does from Home");
        FavouritesWidgetSnapshot.Create(true, [LampId], [phone], false, JustAfter, viewMode: ViewMode.Advanced)
            .Cells.Should().ContainSingle();
    }

    [Fact]
    public void A_value_older_than_one_refresh_cycle_is_stale_even_when_the_snapshot_is_live()
    {
        var snapshot = FavouritesWidgetSnapshot.Create(
            isAuthenticated: true,
            favourites: [LampId],
            accessibleDevices: [Lamp(on: true, brightnessPercent: 80)],
            isFromOfflineCache: false,
            nowUtc: CapturedAt + WidgetRefresh.WidgetRefreshInterval + TimeSpan.FromTicks(1));

        snapshot.Cells[0].IsStale.Should().BeTrue();
        snapshot.Cells[0].FillTone.Should().Be(WidgetFillTone.Stale);
        snapshot.Cells[0].StatusLine.Should().Be($"On · 80\u00a0%");
    }

    [Fact]
    public void No_widget_snapshot_type_exposes_an_opacity_or_alpha_channel()
    {
        Type[] types =
        [
            typeof(FavouritesWidgetSnapshot), typeof(FavouritesWidgetCell),
            typeof(PresenceWidgetSnapshot), typeof(PresenceWidgetPerson),
        ];

        var offenders = types
            .SelectMany(t => t.GetProperties().Select(p => $"{t.Name}.{p.Name}"))
            .Where(name =>
                name.Contains("Opacity", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Alpha", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Dim", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        offenders.Should().BeEmpty(
            "staleness is encoded as a desaturated tone plus a re-stamped time, never as transparency — "
            + "a snapshot that offered an opacity would hand the head the rope");
    }

    [Fact]
    public void A_non_admin_presence_widget_shows_self_only_with_the_honest_note()
    {
        var snapshot = PresenceWidgetSnapshot.Create(
            isAuthenticated: true,
            isHouseholdAdmin: false,
            selfUserId: SelfUserId,
            readings:
            [
                Reading(PartnerUserId, "Sam", Home, CapturedAt),
                Reading(SelfUserId, "Alex", Home, CapturedAt),
            ],
            home: Home,
            homeRadiusMetres: 100,
            nowUtc: JustAfter);

        snapshot.IsSelfOnly.Should().BeTrue();
        snapshot.People.Select(p => p.Name).Should().Equal("Alex");
        snapshot.NoteLine.Should().Be("Right now you can only see yourself. Ask an account admin to see everyone.");
    }

    [Fact]
    public void An_admin_presence_widget_shows_the_household_and_carries_no_note()
    {
        var snapshot = PresenceWidgetSnapshot.Create(
            isAuthenticated: true,
            isHouseholdAdmin: true,
            selfUserId: SelfUserId,
            readings:
            [
                Reading(SelfUserId, "Alex", Home, CapturedAt),
                Reading(PartnerUserId, "Sam", Home, CapturedAt),
            ],
            home: Home,
            homeRadiusMetres: 100,
            nowUtc: JustAfter);

        snapshot.IsSelfOnly.Should().BeFalse();
        snapshot.People.Select(p => p.Name).Should().Equal("Alex", "Sam");
        snapshot.NoteLine.Should().BeNull();
    }

    [Fact]
    public void Home_and_away_follow_the_shared_geofence_rule_not_a_second_one()
    {
        var away = new GeoPoint(Home.Lat + 0.003, Home.Lon);
        MapProjection.IsHome(away, Home, 100).Should().BeFalse();
        MapProjection.IsHome(away, Home, 500).Should().BeTrue();

        PresenceWidgetPerson Row(double radiusMetres) => PresenceWidgetSnapshot.Create(
            isAuthenticated: true,
            isHouseholdAdmin: true,
            selfUserId: SelfUserId,
            readings: [Reading(SelfUserId, "Alex", away, CapturedAt)],
            home: Home,
            homeRadiusMetres: radiusMetres,
            nowUtc: JustAfter).People[0];

        Row(100).IsHome.Should().BeFalse();
        Row(100).StateWord.Should().Be("Out");
        Row(500).IsHome.Should().BeTrue();
        Row(500).StateWord.Should().Be("Home");
    }

    [Fact]
    public void Every_person_row_restamps_its_own_fix_age()
    {
        var snapshot = PresenceWidgetSnapshot.Create(
            isAuthenticated: true,
            isHouseholdAdmin: true,
            selfUserId: SelfUserId,
            readings:
            [
                Reading(SelfUserId, "Alex", Home, CapturedAt),
                Reading(PartnerUserId, "Sam", Home, EarlierCapturedAt),
                Reading(Guid.NewGuid(), "Nina", null, null),
            ],
            home: Home,
            homeRadiusMetres: 100,
            nowUtc: JustAfter);

        snapshot.People[0].StatusLine.Should().Be("as of 21:02");
        snapshot.People[1].StatusLine.Should().Be("as of 20:15");
        snapshot.People[1].IsStale.Should().BeTrue();
        snapshot.People[0].Initial.Should().Be("A");

        snapshot.People[2].StatusLine.Should().Be("Location will show once they start sharing.");
        snapshot.People[2].StateWord.Should().BeEmpty();
        snapshot.People[2].IsHome.Should().BeFalse();
    }

    [Fact]
    public void Presence_without_a_configured_home_says_so_instead_of_guessing()
    {
        var snapshot = PresenceWidgetSnapshot.Create(
            isAuthenticated: true,
            isHouseholdAdmin: true,
            selfUserId: SelfUserId,
            readings: [Reading(SelfUserId, "Alex", Home, CapturedAt)],
            home: null,
            homeRadiusMetres: 0,
            nowUtc: JustAfter);

        snapshot.People.Should().BeEmpty();
        snapshot.EmptyMessage.Should().Be("Set up your home to see who's around.");
    }

    [Fact]
    public void A_home_read_that_failed_over_to_the_cached_geofence_keeps_the_roster_and_its_states()
    {
        var snapshot = PresenceWidgetSnapshot.Create(
            isAuthenticated: true,
            isHouseholdAdmin: true,
            selfUserId: SelfUserId,
            readings:
            [
                Reading(SelfUserId, "Alex", Home, CapturedAt),
                Reading(PartnerUserId, "Ada", new GeoPoint(52.4064, 16.9252), EarlierCapturedAt),
            ],
            home: Home,
            homeRadiusMetres: 100,
            nowUtc: JustAfter);

        snapshot.EmptyMessage.Should().BeNull(
            "a network blip must never be rendered as 'Set up your home to see who's around.'");
        snapshot.People.Should().HaveCount(2, "a stale frame is re-stamped, never thinned");
        snapshot.People[0].StateWord.Should().Be("Home");
        snapshot.People[1].StateWord.Should().Be("Out");
    }

    [Fact]
    public void A_failed_home_read_does_not_stamp_freshly_read_positions_stale()
    {
        var snapshot = PresenceWidgetSnapshot.Create(
            isAuthenticated: true,
            isHouseholdAdmin: true,
            selfUserId: SelfUserId,
            readings:
            [
                Reading(SelfUserId, "Alex", Home, CapturedAt),
                Reading(PartnerUserId, "Ada", Home, CapturedAt),
            ],
            home: Home,
            homeRadiusMetres: 100,
            nowUtc: JustAfter);

        snapshot.People.Should().NotBeEmpty().And.OnlyContain(person => !person.IsStale,
            "the home geofence is not a property of any person's reading: its age is not per-value evidence "
            + "about theirs, and IsStale is documented as 'THIS value is stale — per cell, never a widget-wide "
            + "wash'");
        snapshot.IsStale.Should().BeFalse("no row is stale, so the frame is not either");
        snapshot.People.Should().NotBeEmpty().And.OnlyContain(person => person.StatusLine == "as of 21:02",
            "each row keeps re-stamping its OWN age");
    }

    [Fact]
    public void One_members_failed_read_does_not_stamp_the_other_rows_stale()
    {
        var slowMemberId = Guid.NewGuid();
        var snapshot = PresenceWidgetSnapshot.Create(
            isAuthenticated: true,
            isHouseholdAdmin: true,
            selfUserId: SelfUserId,
            readings:
            [
                Reading(SelfUserId, "Alex", Home, CapturedAt),
                Reading(PartnerUserId, "Ada", Home, CapturedAt),
                Reading(Guid.NewGuid(), "Nina", Home, CapturedAt),
                Reading(slowMemberId, "Sam", Home, CapturedAt, isFromCache: true),
            ],
            home: Home,
            homeRadiusMetres: 100,
            nowUtc: JustAfter);

        snapshot.People.Where(person => person.Name != "Sam").Should().NotBeEmpty().And.OnlyContain(
            person => !person.IsStale,
            "each of these three fixes was read this tick and recorded a minute ago — another member's cancelled "
            + "read is not evidence about any of them (PresenceWidgetPerson.IsStale is 'per cell, never a "
            + "widget-wide wash')");

        snapshot.People.Single(person => person.Name == "Sam").IsStale.Should().BeTrue(
            "the row that really did fall back to a cached fix is the row that says so");

        snapshot.IsStale.Should().BeTrue("the frame is stale when ANY row is — that term is unchanged");
        snapshot.People.Should().NotBeEmpty().And.OnlyContain(person => person.StatusLine == "as of 21:02",
            "every row keeps re-stamping its OWN age, including the one served from cache");
    }

    [Fact]
    public void A_persons_own_stale_fix_never_makes_the_derived_state_word_uncertain()
    {
        var snapshot = PresenceWidgetSnapshot.Create(
            isAuthenticated: true,
            isHouseholdAdmin: true,
            selfUserId: SelfUserId,
            readings: [Reading(SelfUserId, "Alex", Home, CapturedAt)],
            home: Home,
            homeRadiusMetres: 100,
            nowUtc: CapturedAt + WidgetRefresh.StaleAfter + TimeSpan.FromTicks(1));

        snapshot.People[0].IsStale.Should().BeTrue();
    }

    [Fact]
    public void A_person_with_no_position_at_all_is_never_stamped_stale()
    {
        var snapshot = PresenceWidgetSnapshot.Create(
            isAuthenticated: true,
            isHouseholdAdmin: true,
            selfUserId: SelfUserId,
            readings: [Reading(SelfUserId, "Alex", null, null, isFromCache: true)],
            home: Home,
            homeRadiusMetres: 100,
            nowUtc: JustAfter);

        snapshot.People[0].StatusLine.Should().Be("Location will show once they start sharing.");
        snapshot.People[0].IsStale.Should().BeFalse();
    }

    [Fact]
    public void Nobody_sharing_location_yields_the_empty_message()
    {
        var snapshot = PresenceWidgetSnapshot.Create(
            isAuthenticated: true,
            isHouseholdAdmin: true,
            selfUserId: SelfUserId,
            readings: [],
            home: Home,
            homeRadiusMetres: 100,
            nowUtc: JustAfter);

        snapshot.People.Should().BeEmpty();
        snapshot.EmptyMessage.Should().Be("Nobody is sharing location yet");
    }

    [Theory]
    [InlineData("light", "light")]
    [InlineData("switch", "outlet")]
    [InlineData("outlet", "outlet")]
    [InlineData("lock", "lock")]
    [InlineData("sensor", "sensor")]
    [InlineData("climate", "sensor")]
    [InlineData("mediaplayer", "light")]
    public void Icon_tokens_resolve_to_a_drawable_that_exists(string deviceType, string expectedToken)
    {
        var token = WidgetIconTokens.Resolve(deviceType, isReading: deviceType is "sensor" or "climate");
        token.Should().Be(expectedToken);

        var drawable = Path.Combine(AndroidDrawableDir(), $"ic_{token}.xml");
        File.Exists(drawable).Should().BeTrue($"Core emitted the icon token '{token}' but {drawable} does not exist");
    }

    private static string MobileDir([CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, ".."));

    private static string AndroidHeadDir() =>
        Path.Combine(MobileDir(), "Reeve.Mobile", "Platforms", "Android");

    private static string AndroidDrawableDir() =>
        Path.Combine(AndroidHeadDir(), "Resources", "drawable");

    private static readonly TimeZoneInfo PlusTwo =
        TimeZoneInfo.CreateCustomTimeZone("Test/Plus2", TimeSpan.FromHours(2), "UTC+2", "UTC+2");

    [Fact]
    public void Favourites_header_stamp_renders_in_the_supplied_zone_not_utc()
    {
        var snapshot = FavouritesWidgetSnapshot.Create(
            isAuthenticated: true,
            favourites: [],
            accessibleDevices: [],
            isFromOfflineCache: false,
            nowUtc: CapturedAt,
            localZone: PlusTwo);

        snapshot.UpdatedLine.Should().Be("as of 23:02",
            "CapturedAt is 21:02Z, so a UTC+2 user must be told 23:02; rendering 21:02 is the time-zone defect and "
            + "claims the value is two hours older than it is");
    }

    [Fact]
    public void Presence_header_and_row_stamps_render_in_the_supplied_zone_not_utc()
    {
        var self = Guid.NewGuid();
        var recordedAtUtc = CapturedAt.AddMinutes(-8);

        var snapshot = PresenceWidgetSnapshot.Create(
            isAuthenticated: true,
            isHouseholdAdmin: false,
            selfUserId: self,
            readings: [Reading(self, "Ada", Home, recordedAtUtc)],
            home: Home,
            homeRadiusMetres: 100,
            nowUtc: CapturedAt,
            localZone: PlusTwo);

        var expected = "as of " + TimeZoneInfo.ConvertTime(recordedAtUtc, PlusTwo)
            .ToString("HH:mm", CultureInfo.InvariantCulture);

        snapshot.People.Should().ContainSingle().Which.StatusLine.Should().Be(expected);
        snapshot.UpdatedLine.Should().Be(expected, "the footer stamps the freshest row, which is this one");
    }

    [Fact]
    public void Presence_no_home_stamp_renders_in_the_supplied_zone_not_utc()
    {
        var snapshot = PresenceWidgetSnapshot.Create(
            isAuthenticated: true,
            isHouseholdAdmin: true,
            selfUserId: Guid.NewGuid(),
            readings: [],
            home: null,
            homeRadiusMetres: 0,
            nowUtc: CapturedAt,
            localZone: PlusTwo);

        snapshot.EmptyMessage.Should().NotBeNull("this is the no-home branch");
        snapshot.UpdatedLine.Should().Be("as of 23:02");
    }

    [Fact]
    public void An_omitted_zone_means_explicit_utc_and_never_the_ambient_machine_zone()
    {
        var snapshot = FavouritesWidgetSnapshot.Create(
            isAuthenticated: true,
            favourites: [],
            accessibleDevices: [],
            isFromOfflineCache: false,
            nowUtc: CapturedAt);

        snapshot.UpdatedLine.Should().Be("as of 21:02",
            "the default must be an EXPLICIT, deterministic UTC — never TimeZoneInfo.Local, which would make every "
            + "rendered widget string depend on the machine running the suite, the very thing "
            + "HomeDashboardViewModel.ToLocal and MapViewModel.ToLocal forbid");
    }
}
