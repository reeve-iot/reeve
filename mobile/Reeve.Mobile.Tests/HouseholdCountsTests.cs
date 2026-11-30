using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.Household;

namespace Reeve.Mobile.Tests;

public sealed class HouseholdCountsTests
{
    private static readonly Guid LivingRoomId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid KidsRoomId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid ServerRackId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid EmptyRoomId = Guid.Parse("44444444-4444-4444-4444-444444444444");

    private static CanonicalCapabilityStateValue Toggle(bool on) => new(CapabilityKind.Toggle, Toggle: on);

    private static CanonicalCapabilityStateValue Number(double n) => new(CapabilityKind.Number, Number: n);

    private static CapabilityAvailability OnCap(string key) =>
        new(key, CapabilityKind.Toggle, Controllable: true, "Power");

    private static CapabilityAvailability Channels(string key, params ChannelLabel[] labels) =>
        new(key, CapabilityKind.Channel, Controllable: true, "Channels", ChannelLabels: labels);

    private static CapabilityAvailability TempCap(double? min, double? max) =>
        new("sensor.temperature", CapabilityKind.Number, Controllable: false, "Temperature",
            Unit: "celsius", Min: min, Max: max);

    private static IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> State(
        params (string Key, CanonicalCapabilityStateValue? Value)[] entries)
    {
        var map = new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in entries)
        {
            map[key] = value;
        }

        return map;
    }

    private static TypedDeviceSummaryResponse Device(
        Guid id,
        string deviceType,
        DeviceType descriptorType,
        CapabilityAvailability[] capabilities,
        (string Key, CanonicalCapabilityStateValue? Value)[] state,
        Guid? roomId,
        string? roomName,
        string friendlyName) =>
        new(
            Id: id,
            SourceId: "src-" + id.ToString("N")[..6],
            FriendlyName: friendlyName,
            DeviceType: deviceType,
            Availability: "online",
            RoomId: roomId,
            RoomName: roomName,
            CategoryId: null,
            CategoryKey: null,
            CategoryName: null,
            CapturedAtUtc: null,
            LastSeenAtUtc: null,
            Freshness: "fresh",
            IsControllable: true,
            EffectiveAccess: new EffectiveDeviceAccessResponse(id, true, true, "test", null),
            UnmappedProperties: Array.Empty<UnmappedPropertyResponse>(),
            Capabilities: null,
            AvailabilityDescriptor: new CapabilityAvailabilityDescriptor(descriptorType, capabilities),
            CanonicalState: State(state));

    private static TypedDeviceSummaryResponse Light(
        Guid id, bool on, Guid? roomId, string? roomName = "Living room", string name = "Lamp") =>
        Device(id, "light", DeviceType.Light,
            new[] { OnCap("light.isOn") },
            new[] { ("light.isOn", (CanonicalCapabilityStateValue?)Toggle(on)) },
            roomId, roomName, name);

    private static TypedDeviceSummaryResponse Switch(
        Guid id, Guid? roomId, string? roomName, string name, params (int Index, bool IsOn)[] gangs)
    {
        var labels = gangs.Select(g => new ChannelLabel(g.Index, $"Gang {g.Index}")).ToArray();
        var state = gangs
            .Select(g => ($"switch.channels[{g.Index}].isOn", (CanonicalCapabilityStateValue?)Toggle(g.IsOn)))
            .ToArray();
        return Device(id, "switch", DeviceType.Switch,
            new[] { Channels("switch.channels", labels) },
            state, roomId, roomName, name);
    }

    private static TypedDeviceSummaryResponse TempSensor(
        Guid id, double value, double? min, double? max, Guid? roomId, string? roomName, string name) =>
        Device(id, "sensor", DeviceType.Sensor,
            new[] { TempCap(min, max) },
            new[] { ("sensor.temperature", (CanonicalCapabilityStateValue?)Number(value)) },
            roomId, roomName, name);

    private static RoomResponse Room(Guid id, string name, int sortOrder) =>
        new(id, name, sortOrder, Icon: null, DeviceCount: 0, UtilityMeterCount: 0);

    [Fact]
    public void ThingsPairedAndOn_countExactlyTheDeviceOnStateTruth()
    {
        var devices = new[]
        {
            Light(Guid.NewGuid(), on: true, LivingRoomId),
            Light(Guid.NewGuid(), on: false, LivingRoomId),
            Switch(Guid.NewGuid(), LivingRoomId, "Living room", "Hall",
                (1, true), (2, false)),
            TempSensor(Guid.NewGuid(), 21.0, 18, 26, LivingRoomId, "Living room", "Thermo"),
        };

        var counts = HouseholdCounts.From(devices, Array.Empty<RoomResponse>());

        counts.ThingsPaired.Should().Be(4);
        counts.ThingsOn.Should().Be(2);
    }

    [Fact]
    public void Rooms_renderEveryRoomOrdered_withZeroDeviceRoomAndFractionOn()
    {
        var rooms = new[]
        {
            Room(EmptyRoomId, "Attic", sortOrder: 2),
            Room(LivingRoomId, "Living room", sortOrder: 1),
            Room(KidsRoomId, "Kids", sortOrder: 1),
        };
        var devices = new[]
        {
            Light(Guid.NewGuid(), on: true, LivingRoomId),
            Light(Guid.NewGuid(), on: true, LivingRoomId),
            Light(Guid.NewGuid(), on: false, LivingRoomId),
            Light(Guid.NewGuid(), on: false, LivingRoomId),
            Light(Guid.NewGuid(), on: true, KidsRoomId),
        };

        var counts = HouseholdCounts.From(devices, rooms);

        counts.Rooms.Select(r => r.Name).Should().ContainInOrder("Kids", "Living room", "Attic");

        var living = counts.Rooms.Single(r => r.RoomId == LivingRoomId);
        living.DevicesOn.Should().Be(2);
        living.DevicesTotal.Should().Be(4);
        living.FractionOn.Should().Be(0.5);
        living.Aggregate.Should().Contain("2 of 4 on");

        var attic = counts.Rooms.Single(r => r.RoomId == EmptyRoomId);
        attic.DevicesTotal.Should().Be(0);
        attic.DevicesOn.Should().Be(0);
        attic.FractionOn.Should().Be(0.0);
        attic.Aggregate.Should().Contain("0 of 0");
    }

    [Fact]
    public void Rooms_withEmptyRoomsList_groupByRoomName_noRoomDropped()
    {
        var devices = new[]
        {
            Light(Guid.NewGuid(), on: true, LivingRoomId, "Living room", "Lamp A"),
            Light(Guid.NewGuid(), on: false, LivingRoomId, "Living room", "Lamp B"),
            Light(Guid.NewGuid(), on: true, KidsRoomId, "Kids", "Nightlight"),
        };

        var counts = HouseholdCounts.From(devices, Array.Empty<RoomResponse>());

        counts.Rooms.Select(r => r.Name).Should().BeEquivalentTo(new[] { "Kids", "Living room" });
        var living = counts.Rooms.Single(r => r.Name == "Living room");
        living.DevicesTotal.Should().Be(2);
        living.DevicesOn.Should().Be(1);
    }

    [Fact]
    public void Rooms_doNotCountAnUnreachableDeviceThatLastReportedOn_butCountAReachableOne()
    {
        var rooms = new[] { Room(LivingRoomId, "Living room", 1) };
        var devices = new[]
        {
            Light(Guid.NewGuid(), on: true, LivingRoomId),
            Offline(Light(Guid.NewGuid(), on: true, LivingRoomId)),
            Offline(Light(Guid.NewGuid(), on: true, LivingRoomId)) with { Availability = "orphaned" },
        };

        var living = HouseholdCounts.From(devices, rooms).Rooms.Single();

        living.DevicesOn.Should().Be(1, "an unreachable device's on-state is unknown");
        living.DevicesTotal.Should().Be(3);
    }

    [Fact]
    public void Room_ofOnlyUnreachableDevices_countsNoneOn()
    {
        var rooms = new[] { Room(LivingRoomId, "Living room", 1) };
        var devices = new[] { Offline(Light(Guid.NewGuid(), on: true, LivingRoomId)) };

        var living = HouseholdCounts.From(devices, rooms).Rooms.Single();

        living.DevicesOn.Should().Be(0);
        living.FractionOn.Should().Be(0.0);
    }

    [Fact]
    public void UnassignedDevice_countsInPairedAndOn_butNoRoomBand()
    {
        var rooms = new[] { Room(LivingRoomId, "Living room", 1) };
        var devices = new[]
        {
            Light(Guid.NewGuid(), on: true, LivingRoomId),
            Light(Guid.NewGuid(), on: true, roomId: null, roomName: null, name: "Homeless lamp"),
        };

        var counts = HouseholdCounts.From(devices, rooms);

        counts.ThingsPaired.Should().Be(2);
        counts.ThingsOn.Should().Be(2);
        counts.Rooms.Should().ContainSingle();
        counts.Rooms[0].DevicesTotal.Should().Be(1);
    }

    [Fact]
    public void ARoomFilter_narrowsTheRoomsOnly_whileTotalsAndSummaryCoverEveryDevice()
    {
        var rooms = new[] { Room(LivingRoomId, "Living room", 1) };
        var hidden = Light(Guid.NewGuid(), on: true, LivingRoomId, "Living room", "Hidden");
        var devices = new[] { hidden, Light(Guid.NewGuid(), on: true, LivingRoomId, "Living room", "Shown") };

        var counts = HouseholdCounts.From(devices, rooms, device => device.Id != hidden.Id);

        counts.ThingsOn.Should().Be(2);
        counts.Rooms.Single().DevicesOn.Should().Be(1);
        counts.Rooms.Single().DevicesTotal.Should().Be(1);
        counts.Summary.Should().Equal(HouseholdCounts.From(devices, rooms).Summary);
    }

    [Fact]
    public void PartialMultiGangSwitch_isCountedOn_exactlyAsDeviceOnStateReports()
    {
        var partial = Switch(Guid.NewGuid(), LivingRoomId, "Living room", "Hallway",
            (1, true), (2, false), (3, false));

        DeviceOnState.Evaluate(partial).IsOn.Should().BeTrue();
        DeviceOnState.Evaluate(partial).IsPartial.Should().BeTrue();

        var counts = HouseholdCounts.From(new[] { partial }, Array.Empty<RoomResponse>());

        counts.ThingsOn.Should().Be(1);
    }

    private static TypedDeviceSummaryResponse Thermostat(Guid id, double current, Guid? roomId = null, string? roomName = null) =>
        Device(id, "climate", DeviceType.Climate,
            new[] { new CapabilityAvailability("climate.currentTemperature", CapabilityKind.Number, Controllable: false, "Current temperature", Unit: "celsius") },
            new[] { ("climate.currentTemperature", (CanonicalCapabilityStateValue?)Number(current)) },
            roomId, roomName, "Thermostat");

    private static TypedDeviceSummaryResponse Outlet(Guid id, double? watts) =>
        Device(id, "outlet", DeviceType.Outlet,
            watts is null
                ? Array.Empty<CapabilityAvailability>()
                : new[] { new CapabilityAvailability("outlet.power.power", CapabilityKind.Number, Controllable: false, "Power", Unit: "watt") },
            watts is null
                ? Array.Empty<(string, CanonicalCapabilityStateValue?)>()
                : new[] { ("outlet.power.power", (CanonicalCapabilityStateValue?)Number(watts.Value)) },
            null, null, "Plug");

    private static TypedDeviceSummaryResponse Contact(Guid id, bool open) =>
        Device(id, "sensor", DeviceType.Sensor,
            new[] { new CapabilityAvailability("sensor.contactOpen", CapabilityKind.Toggle, Controllable: false, "Contact open") },
            new[] { ("sensor.contactOpen", (CanonicalCapabilityStateValue?)Toggle(open)) },
            null, null, "Door");

    private static TypedDeviceSummaryResponse Offline(TypedDeviceSummaryResponse device) => device with { Availability = "offline" };

    private static HomeStat Stat(IReadOnlyList<HomeStat> summary, HomeStatKind kind) => summary.Single(stat => stat.Kind == kind);

    [Fact]
    public void Summary_isEmpty_whenTheHouseholdHasNothingToReport()
    {
        HomeSummary.From([]).Should().BeEmpty();
        HomeSummary.From([Switch(Guid.NewGuid(), null, null, "Hall", (1, true))]).Should().BeEmpty();
    }

    [Fact]
    public void Summary_lights_countsOnLights_andIsAbsentWithoutAnyLight()
    {
        var withLights = HomeSummary.From([
            Light(Guid.NewGuid(), on: true, null), Light(Guid.NewGuid(), on: true, null), Light(Guid.NewGuid(), on: false, null)]);
        var lights = Stat(withLights, HomeStatKind.Lights);
        lights.Value.Should().Be("2 on");
        lights.Tone.Should().Be(TileTone.Warn);

        var allOff = Stat(HomeSummary.From([Light(Guid.NewGuid(), on: false, null)]), HomeStatKind.Lights);
        allOff.Value.Should().Be("0 on");
        allOff.Tone.Should().Be(TileTone.None, "amber is a light that is on, so an all-off house has none");

        HomeSummary.From([TempSensor(Guid.NewGuid(), 21, null, null, null, null, "T")])
            .Should().NotContain(stat => stat.Kind == HomeStatKind.Lights);
    }

    private static TypedDeviceSummaryResponse PresentedAsLight(TypedDeviceSummaryResponse device) =>
        device with
        {
            BasicTilePreferences = new BasicTilePreferencesDto("auto", BasicTileStateLineDto.Auto, BasicTileVisibility.Auto)
            {
                PresentsAs = BasicTilePresentation.Light,
            },
        };

    [Fact]
    public void Summary_lights_includesASwitchOrOutletTheHouseholdPresentsAsALight_andOnlyThen()
    {
        var plainSwitch = Switch(Guid.NewGuid(), null, null, "Hall", (1, true));
        HomeSummary.From([plainSwitch]).Should().NotContain(stat => stat.Kind == HomeStatKind.Lights);

        var stats = HomeSummary.From([
            PresentedAsLight(Switch(Guid.NewGuid(), null, null, "Hall", (1, false), (2, true))),
            PresentedAsLight(Switch(Guid.NewGuid(), null, null, "Landing", (1, false))),
            plainSwitch,
            Light(Guid.NewGuid(), on: false, null)]);

        Stat(stats, HomeStatKind.Lights).Value.Should().Be("1 on", "any gang on makes the switch a light that is on; a plain switch is no light");
        Stat(stats, HomeStatKind.Lights).Tone.Should().Be(TileTone.Warn);
    }

    [Fact]
    public void Summary_lights_leavesOutASilentOrStatelessLight()
    {
        var stats = HomeSummary.From([
            Light(Guid.NewGuid(), on: true, null),
            Light(Guid.NewGuid(), on: true, null) with { Silent = true },
            Light(Guid.NewGuid(), on: true, null) with { CanonicalState = null }]);

        Stat(stats, HomeStatKind.Lights).Value.Should().Be("1 on");
        HomeSummary.From([Light(Guid.NewGuid(), on: true, null) with { Silent = true }])
            .Should().NotContain(stat => stat.Kind == HomeStatKind.Lights, "a house whose only light is unavailable has no lights card");
    }

    private static TypedDeviceSummaryResponse Plug(Guid roomId, bool on) =>
        Switch(Guid.NewGuid(), roomId, "Kitchen", "Plug", (1, on)) with
        {
            BasicTilePreferences = new BasicTilePreferencesDto("auto", BasicTileStateLineDto.Auto, BasicTileVisibility.Auto)
            {
                PresentsAs = BasicTilePresentation.Outlet,
            },
        };

    [Fact]
    public void RoomLightsOn_ignoresPlugsAndSwitches_butCountsAnythingPresentedAsALight()
    {
        var rooms = new[] { Room(LivingRoomId, "Kitchen", 1), Room(KidsRoomId, "Kids", 2) };

        var onlyPlugs = HouseholdCounts.From([
            Plug(LivingRoomId, on: true),
            Switch(Guid.NewGuid(), LivingRoomId, "Kitchen", "Wall switch", (1, true)),
            Light(Guid.NewGuid(), on: false, LivingRoomId, "Kitchen")], rooms).Rooms.Single(r => r.RoomId == LivingRoomId);
        onlyPlugs.LightsOn.Should().Be(0, "an on outlet or plain switch is not a light");
        onlyPlugs.DevicesOn.Should().Be(2, "the every-device count is unchanged");

        var lit = HouseholdCounts.From([
            PresentedAsLight(Switch(Guid.NewGuid(), KidsRoomId, "Kids", "Hall", (1, true))),
            Light(Guid.NewGuid(), on: true, KidsRoomId, "Kids"),
            Plug(KidsRoomId, on: true)], rooms).Rooms.Single(r => r.RoomId == KidsRoomId);
        lit.LightsOn.Should().Be(2);
    }

    [Fact]
    public void RoomLightsOn_doesNotCountAnUnreachableLight()
    {
        var rooms = new[] { Room(LivingRoomId, "Living room", 1) };

        var living = HouseholdCounts.From([
            Light(Guid.NewGuid(), on: true, LivingRoomId),
            Offline(Light(Guid.NewGuid(), on: true, LivingRoomId))], rooms).Rooms.Single();

        living.LightsOn.Should().Be(1);
    }

    [Fact]
    public void RoomLightsOn_agreesWithTheSummaryLightsStat_overTheWholeHousehold()
    {
        var rooms = new[] { Room(LivingRoomId, "Living room", 1) };
        var devices = new[]
        {
            Light(Guid.NewGuid(), on: true, LivingRoomId),
            PresentedAsLight(Switch(Guid.NewGuid(), LivingRoomId, "Living room", "Hall", (1, true))),
            Plug(LivingRoomId, on: true),
            Offline(Light(Guid.NewGuid(), on: true, LivingRoomId)),
        };

        var counts = HouseholdCounts.From(devices, rooms);

        Stat(counts.Summary, HomeStatKind.Lights).Value.Should().Be($"{counts.Rooms.Single().LightsOn} on");
    }

    [Fact]
    public void Summary_leavesAnOrphanedDeviceOut_likeAnOfflineOne()
    {
        var stats = HomeSummary.From([
            Light(Guid.NewGuid(), on: true, null),
            Light(Guid.NewGuid(), on: true, null) with { Availability = "orphaned" },
            TempSensor(Guid.NewGuid(), 40, null, null, null, null, "Dead") with { Availability = "orphaned" }]);

        Stat(stats, HomeStatKind.Lights).Value.Should().Be("1 on");
        stats.Should().NotContain(stat => stat.Kind == HomeStatKind.Inside);
    }

    [Fact]
    public void Summary_inside_prefersThermostats_elseAveragesSensors_andIsAbsentWithNeither()
    {
        var sensorsOnly = Stat(HomeSummary.From([
            TempSensor(Guid.NewGuid(), 20, null, null, null, null, "A"), TempSensor(Guid.NewGuid(), 24, null, null, null, null, "B")]),
            HomeStatKind.Inside);
        sensorsOnly.Value.Should().Be(CanonicalValueFormatter.Number(22, "celsius"));
        sensorsOnly.Label.Should().Be("Temperature", "a sensor average may include an outdoor one, so it is not called inside");

        var withThermostat = Stat(HomeSummary.From([
            Thermostat(Guid.NewGuid(), 21), TempSensor(Guid.NewGuid(), 5, null, null, null, null, "Outdoor")]),
            HomeStatKind.Inside);
        withThermostat.Value.Should().Be(CanonicalValueFormatter.Number(21, "celsius"));
        withThermostat.Label.Should().Be("Inside");

        HomeSummary.From([Light(Guid.NewGuid(), true, null)]).Should().NotContain(stat => stat.Kind == HomeStatKind.Inside);
    }

    [Fact]
    public void Summary_and_room_leaveOutADeviceTheHouseholdExcludesFromTheAverageTemperature()
    {
        var indoor = TempSensor(Guid.NewGuid(), 21, null, null, LivingRoomId, "Living room", "Indoor");
        var outdoor = TempSensor(Guid.NewGuid(), 3, null, null, LivingRoomId, "Living room", "Outdoor")
            with { ExcludeFromAverageTemperature = true };
        var thermostat = Thermostat(Guid.NewGuid(), 30, LivingRoomId, "Living room") with { ExcludeFromAverageTemperature = true };

        var inside = Stat(HomeSummary.From([indoor, outdoor, thermostat]), HomeStatKind.Inside);
        inside.Value.Should().Be(CanonicalValueFormatter.Number(21, "celsius"));
        inside.Label.Should().Be("Temperature", "the excluded thermostat no longer takes the average over");

        var room = HouseholdCounts.From([indoor, outdoor, thermostat], [Room(LivingRoomId, "Living room", 1)]).Rooms.Single();
        room.Temperature.Should().Be(CanonicalValueFormatter.Number(21, "celsius"));

        HomeSummary.From([outdoor]).Should().NotContain(stat => stat.Kind == HomeStatKind.Inside);
    }

    [Fact]
    public void Summary_countsEveryTemperatureReadingBehindTheThermostats_aWaterHeaterUnlessExcluded()
    {
        var indoor = TempSensor(Guid.NewGuid(), 21, null, null, LivingRoomId, "Living room", "Indoor");
        var tank = Device(Guid.NewGuid(), "waterheater", DeviceType.WaterHeater,
            new[] { new CapabilityAvailability("waterheater.currentTemperature", CapabilityKind.Number, Controllable: false, "Current temperature", Unit: "celsius") },
            new[]
            {
                ("waterheater.currentTemperature", (CanonicalCapabilityStateValue?)Number(55)),
                ("waterheater.targetTemperature", (CanonicalCapabilityStateValue?)Number(60)),
            },
            LivingRoomId, "Living room", "Boiler");

        Stat(HomeSummary.From([indoor, tank]), HomeStatKind.Inside).Value
            .Should().Be(CanonicalValueFormatter.Number(38, "celsius"), "the same key rule as the web counts the tank");
        Stat(HomeSummary.From([indoor, tank with { ExcludeFromAverageTemperature = true }]), HomeStatKind.Inside).Value
            .Should().Be(CanonicalValueFormatter.Number(21, "celsius"));
    }

    [Fact]
    public void Summary_power_sumsDraw_skipsExport_andIsAbsentWhenNothingReportsPower()
    {
        var power = Stat(HomeSummary.From([Outlet(Guid.NewGuid(), 100), Outlet(Guid.NewGuid(), 212.4), Outlet(Guid.NewGuid(), -50)]), HomeStatKind.Power);
        power.Value.Should().Be(CanonicalValueFormatter.Number(312.4, "watt"));
        power.Tone.Should().Be(TileTone.Ok);

        var zero = Stat(HomeSummary.From([Outlet(Guid.NewGuid(), 0)]), HomeStatKind.Power);
        zero.Value.Should().Be(CanonicalValueFormatter.Number(0, "watt"), "zero watts is a reading, not an absence");

        HomeSummary.From([Outlet(Guid.NewGuid(), null)]).Should().NotContain(stat => stat.Kind == HomeStatKind.Power);
    }

    [Fact]
    public void Summary_power_isTheWholeHomeMainMeterAlone_whenOneReports()
    {
        var mains = Outlet(Guid.NewGuid(), 1446);
        var tv = Outlet(Guid.NewGuid(), 96);
        var coffee = Outlet(Guid.NewGuid(), 3.2);
        var fridge = Outlet(Guid.NewGuid(), 80);
        var devices = new[] { mains, tv, coffee, fridge };
        MainMeterDevice[] mainMeter = [new(mains.Id, "outlet.power.energy", [tv.Id, coffee.Id])];

        Stat(HomeSummary.From(devices, mainMeter), HomeStatKind.Power).Value
            .Should().Be(CanonicalValueFormatter.Number(1446, "watt"));
        Stat(HomeSummary.From(devices, []), HomeStatKind.Power).Value
            .Should().Be(CanonicalValueFormatter.Number(1625.2, "watt"));
        Stat(HomeSummary.From([Offline(mains), tv, coffee, fridge], mainMeter), HomeStatKind.Power).Value
            .Should().Be(CanonicalValueFormatter.Number(99.2, "watt"), "an unreachable main meter is replaced by the meters behind it");
        Stat(HomeSummary.From([Offline(mains), Offline(tv), Offline(coffee), fridge], mainMeter), HomeStatKind.Power).Value
            .Should().Be(CanonicalValueFormatter.Number(80, "watt"), "with nothing under the main meter reporting, every device is summed");
    }

    [Fact]
    public void Summary_power_replacesOnlyTheMainMeterThatIsNotReporting_byItsOwnSubMeters()
    {
        var house = Outlet(Guid.NewGuid(), 1446);
        var tv = Outlet(Guid.NewGuid(), 96);
        var garage = Outlet(Guid.NewGuid(), 500);
        var charger = Outlet(Guid.NewGuid(), 2200);
        MainMeterDevice[] mains = [new(house.Id, "outlet.power.energy", [tv.Id]), new(garage.Id, "outlet.power.energy", [charger.Id])];

        Stat(HomeSummary.From([house, tv, Offline(garage), charger], mains), HomeStatKind.Power).Value
            .Should().Be(CanonicalValueFormatter.Number(3646, "watt"));
    }

    [Fact]
    public void Summary_power_countsOnlyTheReadingTheMainMeterReads_onADeviceWithSeveral()
    {
        var mains = Outlet(Guid.NewGuid(), 1446) with
        {
            CanonicalState = new Dictionary<string, CanonicalCapabilityStateValue?> { ["outlet.power.power"] = Number(1446), ["sensor.power"] = Number(500) },
        };
        var tv = Outlet(Guid.NewGuid(), 96);

        Stat(HomeSummary.From([mains, tv], [new MainMeterDevice(mains.Id, "outlet.power.power", [tv.Id])]), HomeStatKind.Power).Value
            .Should().Be(CanonicalValueFormatter.Number(1446, "watt"));
        Stat(HomeSummary.From([mains, tv], [new MainMeterDevice(mains.Id, "outlet.power.energy", [tv.Id])]), HomeStatKind.Power).Value
            .Should().Be(CanonicalValueFormatter.Number(1946, "watt"));
    }

    [Fact]
    public void Summary_doors_readsClosedOrHowManyAreOpen_andIsAbsentWithoutContactSensors()
    {
        Stat(HomeSummary.From([Contact(Guid.NewGuid(), false)]), HomeStatKind.Doors).Value.Should().Be("Closed");
        Stat(HomeSummary.From([Contact(Guid.NewGuid(), false)]), HomeStatKind.Doors).Tone.Should().Be(TileTone.Info);

        var open = Stat(HomeSummary.From([Contact(Guid.NewGuid(), true), Contact(Guid.NewGuid(), true), Contact(Guid.NewGuid(), false)]), HomeStatKind.Doors);
        open.Value.Should().Be("2 open");
        open.Tone.Should().Be(TileTone.Warn);

        HomeSummary.From([Light(Guid.NewGuid(), true, null)]).Should().NotContain(stat => stat.Kind == HomeStatKind.Doors);
    }

    [Fact]
    public void Summary_leavesOutUnreachableDevices()
    {
        var summary = HomeSummary.From([
            Offline(Contact(Guid.NewGuid(), true)),
            Offline(Outlet(Guid.NewGuid(), 500)),
            Offline(TempSensor(Guid.NewGuid(), 40, null, null, null, null, "Dead")),
            Light(Guid.NewGuid(), on: true, null)]);

        summary.Select(stat => stat.Kind).Should().Equal(HomeStatKind.Lights);
    }

    [Fact]
    public void Rooms_carryTheirTemperature_onlyWhenAReachableDeviceInThemReportsOne()
    {
        var rooms = new[] { Room(LivingRoomId, "Living room", 1), Room(KidsRoomId, "Kids", 2), Room(EmptyRoomId, "Attic", 3) };
        var devices = new[]
        {
            TempSensor(Guid.NewGuid(), 21.6, null, null, LivingRoomId, "Living room", "Thermo"),
            Offline(TempSensor(Guid.NewGuid(), 40, null, null, KidsRoomId, "Kids", "Dead")),
            Light(Guid.NewGuid(), on: true, KidsRoomId, "Kids"),
        };

        var counts = HouseholdCounts.From(devices, rooms);

        counts.Rooms.Single(r => r.Name == "Living room").Temperature.Should().Be(CanonicalValueFormatter.Number(21.6, "celsius"));
        counts.Rooms.Single(r => r.Name == "Kids").Temperature.Should().BeNull();
        counts.Rooms.Single(r => r.Name == "Attic").Temperature.Should().BeNull();
    }
}
