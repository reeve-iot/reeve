using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Tests;

public sealed class DeviceGroupPatcherTests
{
    private static readonly DateTimeOffset T0 = new(2026, 7, 23, 9, 30, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset T1 = new(2026, 7, 23, 9, 31, 0, TimeSpan.Zero);

    private static CapabilityAvailabilityDescriptor LightDescriptor() =>
        new(DeviceType.Light, [new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, Controllable: true, "Power")]);

    private static IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> LightState(bool on) =>
        new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.OrdinalIgnoreCase)
        {
            ["light.isOn"] = new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: on),
        };

    private static TypedDeviceSummaryResponse Light(Guid id, bool on, Guid roomId, string roomName, string name) =>
        new(
            Id: id,
            SourceId: "src-" + id.ToString("N")[..6],
            FriendlyName: name,
            DeviceType: "light",
            Availability: "online",
            RoomId: roomId,
            RoomName: roomName,
            CategoryId: null,
            CategoryKey: null,
            CategoryName: null,
            CapturedAtUtc: T0,
            LastSeenAtUtc: T0,
            Freshness: "fresh",
            IsControllable: true,
            EffectiveAccess: new EffectiveDeviceAccessResponse(id, true, true, "test", null),
            UnmappedProperties: Array.Empty<UnmappedPropertyResponse>(),
            Capabilities: null,
            AvailabilityDescriptor: LightDescriptor(),
            CanonicalState: LightState(on));

    private static readonly Guid Kitchen = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Living = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid KitchenLampA = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid KitchenLampB = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002");
    private static readonly Guid LivingLamp = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001");

    private static (ObservableCollection<DeviceTileGroup> Groups, TypedDeviceSummaryResponse[] Devices) Household(
        bool kitchenLampBOn = false)
    {
        var rooms = new[]
        {
            TestData.CreateRoom(Kitchen, "Kitchen", 1),
            TestData.CreateRoom(Living, "Living room", 2),
        };
        var devices = new[]
        {
            Light(KitchenLampA, on: true, Kitchen, "Kitchen", "Apple lamp"),
            Light(KitchenLampB, on: kitchenLampBOn, Kitchen, "Kitchen", "Zebra lamp"),
            Light(LivingLamp, on: true, Living, "Living room", "Sofa lamp"),
        };
        var sections = DeviceSectioning.Project(devices, rooms, T0.ToLocalTime());
        var groups = new ObservableCollection<DeviceTileGroup>(sections.Select(DeviceTileGroup.From));
        return (groups, devices);
    }

    [Fact]
    public void TryPatch_replaces_only_the_changed_tile_in_place_and_never_resets_a_group()
    {
        var (groups, devices) = Household(kitchenLampBOn: false);
        var kitchen = groups.Single(g => g.Header == "Kitchen");
        var living = groups.Single(g => g.Header == "Living room");

        var outerEvents = new List<NotifyCollectionChangedEventArgs>();
        groups.CollectionChanged += (_, e) => outerEvents.Add(e);
        var kitchenEvents = new List<NotifyCollectionChangedEventArgs>();
        kitchen.CollectionChanged += (_, e) => kitchenEvents.Add(e);
        var livingEvents = new List<NotifyCollectionChangedEventArgs>();
        living.CollectionChanged += (_, e) => livingEvents.Add(e);

        var previous = devices[1];
        var updated = previous with { CanonicalState = LightState(on: true), CapturedAtUtc = T1 };

        var handled = DeviceGroupPatcher.TryPatch(groups, previous, updated, T1.ToLocalTime());

        handled.Should().BeTrue();
        outerEvents.Should().BeEmpty("a state-only push must not add/remove/replace whole groups");
        kitchenEvents.Should().ContainSingle().Which.Action.Should().Be(NotifyCollectionChangedAction.Replace);
        livingEvents.Should().BeEmpty();
        groups.Single(g => g.Header == "Living room").Should().BeSameAs(living);
        groups.Single(g => g.Header == "Kitchen").Should().BeSameAs(kitchen);
    }

    [Fact]
    public void TryPatch_shifts_the_changed_rooms_aggregate_in_place_and_patches_the_tile()
    {
        var (groups, devices) = Household(kitchenLampBOn: false);
        var kitchen = groups.Single(g => g.Header == "Kitchen");
        kitchen.Aggregate.Should().Be("1 on");

        var aggregateChanges = new List<string>();
        ((INotifyPropertyChanged)kitchen).PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DeviceTileGroup.Aggregate))
            {
                aggregateChanges.Add(kitchen.Aggregate);
            }
        };

        var previous = devices[1];
        var updated = previous with { CanonicalState = LightState(on: true), CapturedAtUtc = T1 };

        DeviceGroupPatcher.TryPatch(groups, previous, updated, T1.ToLocalTime()).Should().BeTrue();

        kitchen.Aggregate.Should().Be("2 on", "the toggled-on device shifts its room's on-count by +1");
        aggregateChanges.Should().ContainSingle().Which.Should().Be("2 on",
            "the aggregate is re-stamped in place via a self-notifying property so the group head re-reads it");
        kitchen.Single(t => t.DeviceId == KitchenLampB).Visual.Should().Be(DeviceTileVisualState.OnBinary);
    }

    [Fact]
    public void TryPatch_on_a_non_state_flipping_push_restamps_the_tile_but_keeps_the_aggregate()
    {
        var (groups, devices) = Household(kitchenLampBOn: false);

        var previous = devices[0];
        var updated = previous with { CapturedAtUtc = T1 };
        var devicesTileBefore = groups.Single(g => g.Header == "Kitchen").Single(t => t.DeviceId == KitchenLampA);
        var siblingBefore = groups.Single(g => g.Header == "Kitchen").Single(t => t.DeviceId == KitchenLampB);

        DeviceGroupPatcher.TryPatch(groups, previous, updated, T1.ToLocalTime()).Should().BeTrue();

        var kitchen = groups.Single(g => g.Header == "Kitchen");
        kitchen.Aggregate.Should().Be("1 on", "on-count is unchanged when the push does not flip on/off");
        kitchen.Single(t => t.DeviceId == KitchenLampA).Should().NotBeSameAs(devicesTileBefore,
            "the pushed device's tile is rebuilt from the fresh summary");
        kitchen.Single(t => t.DeviceId == KitchenLampB).Should().BeSameAs(siblingBefore,
            "a sibling tile in the same group is not touched");
    }

    [Fact]
    public void TryPatch_decrements_the_aggregate_when_a_device_turns_off()
    {
        var (groups, devices) = Household(kitchenLampBOn: true);
        groups.Single(g => g.Header == "Kitchen").Aggregate.Should().Be("2 on");

        var previous = devices[1];
        var updated = previous with { CanonicalState = LightState(on: false), CapturedAtUtc = T1 };

        DeviceGroupPatcher.TryPatch(groups, previous, updated, T1.ToLocalTime()).Should().BeTrue();

        groups.Single(g => g.Header == "Kitchen").Aggregate.Should().Be("1 on");
    }

    [Fact]
    public void TryPatch_returns_false_and_touches_nothing_when_the_device_is_in_no_group()
    {
        var (groups, _) = Household();
        var snapshot = groups.ToList();
        var outerEvents = new List<NotifyCollectionChangedEventArgs>();
        groups.CollectionChanged += (_, e) => outerEvents.Add(e);
        var innerEvents = new List<NotifyCollectionChangedEventArgs>();
        foreach (var g in groups)
        {
            g.CollectionChanged += (_, e) => innerEvents.Add(e);
        }

        var stranger = Light(Guid.NewGuid(), on: true, Guid.NewGuid(), "Nowhere", "Ghost");
        var updated = stranger with { CanonicalState = LightState(on: false) };

        var handled = DeviceGroupPatcher.TryPatch(groups, stranger, updated, T1.ToLocalTime());

        handled.Should().BeFalse("an unrecognised device must fall back to a full rebuild, not a partial patch");
        outerEvents.Should().BeEmpty();
        innerEvents.Should().BeEmpty();
        groups.Should().Equal(snapshot);
    }

    [Fact]
    public void TryPatch_counts_a_device_that_goes_unreachable_out_of_its_rooms_on_count_and_back_in()
    {
        var (groups, devices) = Household(kitchenLampBOn: false);
        var kitchen = groups.Single(g => g.Header == "Kitchen");
        var lamp = devices[0];
        var offline = lamp with { Availability = "offline", CapturedAtUtc = T1 };

        DeviceGroupPatcher.TryPatch(groups, lamp, offline, T1.ToLocalTime()).Should().BeTrue();
        kitchen.Aggregate.Should().Be("0 on", "an unreachable device's on-state is unknown");

        var back = offline with { Availability = "online", CapturedAtUtc = T1.AddSeconds(1) };
        DeviceGroupPatcher.TryPatch(groups, offline, back, T1.ToLocalTime()).Should().BeTrue();
        kitchen.Aggregate.Should().Be("1 on");
    }

    [Fact]
    public void TryPatch_returns_false_when_the_row_is_for_a_different_device()
    {
        var (groups, devices) = Household();
        var previous = devices[1];
        var mismatched = Light(Guid.NewGuid(), on: true, Kitchen, "Kitchen", "Zebra lamp");

        DeviceGroupPatcher.TryPatch(groups, previous, mismatched, T1.ToLocalTime())
            .Should().BeFalse();
    }
}
