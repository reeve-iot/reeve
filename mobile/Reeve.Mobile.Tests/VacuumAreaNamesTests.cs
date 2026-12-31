using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.ViewModels;
using Reeve.Mobile.Core.ViewModels.Controls;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class VacuumAreaNamesTests
{
    private const string Selected = "vacuum.selectedAreas";
    private const string Current = "vacuum.currentArea";

    private static readonly string[] Offered = ["Kitchen", "11001", "11002"];

    private static TypedDeviceDetailResponse Vacuum(Guid id, string[] selected, string? current = null)
    {
        var state = new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.OrdinalIgnoreCase)
        {
            [Selected] = new(CapabilityKind.TokenSet) { Tokens = selected },
        };
        if (current is not null)
        {
            state[Current] = new(CapabilityKind.OpenEnum, Text: current);
        }

        var detail = TestData.CreateDeviceDetail(id, canControl: true);
        return detail with
        {
            AvailabilityDescriptor = new CapabilityAvailabilityDescriptor(DeviceType.Vacuum,
            [
                new CapabilityAvailability(Selected, CapabilityKind.TokenSet, Controllable: true, Label: "Selected areas", AllowedTokens: Offered),
                new CapabilityAvailability(Current, CapabilityKind.OpenEnum, Controllable: false, Label: "Current area", AllowedTokens: Offered),
            ]),
            CanonicalState = state,
        };
    }

    private static Dictionary<string, string> Labels(params (string Area, string Label)[] pairs) =>
        pairs.ToDictionary(pair => pair.Area, pair => pair.Label);

    private static string Reading(DeviceControlRowBuilder.Result result, string key) =>
        result.Readings.OfType<ReadingControlRow>().Single(row => row.Key == key).ValueDisplay;

    [Fact]
    public void An_admin_label_wins_over_the_devices_own_name()
    {
        var naming = AreaNaming.From(Vacuum(Guid.NewGuid(), []).AvailabilityDescriptor, Labels(("Kitchen", "Kuchnia"), ("11001", "Salon")));

        naming.NameOf("Kitchen").Should().Be("Kuchnia");
        naming.NameOf("11001").Should().Be("Salon");
    }

    [Fact]
    public void Without_a_label_the_devices_own_name_shows_and_a_bare_id_reads_as_Unnamed_area_by_position()
    {
        var naming = AreaNaming.From(Vacuum(Guid.NewGuid(), []).AvailabilityDescriptor, null);

        naming.NameOf("Kitchen").Should().Be("Kitchen");
        naming.NameOf("11001").Should().Be("Unnamed area 1");
        naming.NameOf("11002").Should().Be("Unnamed area 2");
    }

    [Fact]
    public void Labelling_one_unnamed_area_leaves_its_siblings_numbers_alone()
    {
        var naming = AreaNaming.From(Vacuum(Guid.NewGuid(), []).AvailabilityDescriptor, Labels(("11001", "Salon")));

        naming.NameOf("11001").Should().Be("Salon");
        naming.NameOf("11002").Should().Be("Unnamed area 2");
    }

    [Fact]
    public void A_single_unnamed_area_is_not_numbered()
    {
        AreaNaming.Unlabelled.NameOf("Area 7").Should().Be("Unnamed area");
    }

    [Fact]
    public void The_selected_areas_row_names_every_area_it_lists()
    {
        var detail = Vacuum(Guid.NewGuid(), ["Kitchen", "11001", "11002"]);
        var naming = AreaNaming.From(detail.AvailabilityDescriptor, Labels(("Kitchen", "Kuchnia"), ("11001", "Salon")));

        var result = DeviceControlRowBuilder.Build(detail, canControl: true, _ => Task.CompletedTask, naming);

        Reading(result, Selected).Should().Be("Kuchnia, Salon, Unnamed area 2");
    }

    [Fact]
    public void The_current_area_row_is_named_against_the_same_offered_list()
    {
        var detail = Vacuum(Guid.NewGuid(), [], current: "11002");
        var naming = AreaNaming.From(detail.AvailabilityDescriptor, Labels(("11001", "Salon")));

        var result = DeviceControlRowBuilder.Build(detail, canControl: true, _ => Task.CompletedTask, naming);

        Reading(result, Current).Should().Be("Unnamed area 2");
    }

    [Fact]
    public void An_empty_selection_still_reads_All()
    {
        var detail = Vacuum(Guid.NewGuid(), []);

        var result = DeviceControlRowBuilder.Build(detail, canControl: true, _ => Task.CompletedTask,
            AreaNaming.From(detail.AvailabilityDescriptor, Labels(("Kitchen", "Kuchnia"))));

        Reading(result, Selected).Should().Be("All");
    }

    [Fact]
    public async Task A_live_push_to_the_detail_screen_keeps_the_admin_labels()
    {
        var id = Guid.NewGuid();
        var updates = new FakeDeviceUpdatesClient();
        var api = new FakeReeveApiClient
        {
            DeviceHandler = (_, _) => Task.FromResult(Vacuum(id, ["Kitchen"], current: "Kitchen")),
            AreaLabelsHandler = (_, _) => Task.FromResult(new DeviceAreaLabelsResponse(Labels(("11001", "Salon")))),
        };
        var sut = new DeviceDetailViewModel(api, new FakeOfflineCacheStore(), new FakeNavigator(), updates, new ViewModeService(api));
        await sut.LoadAsync(id);

        var pushed = Vacuum(id, ["11001"], current: "11001");
        updates.RaiseDeviceDefinitionChanged(new DeviceDefinitionChangedEvent(id, "Vacuum", pushed.AvailabilityDescriptor, []));
        updates.RaiseDeviceStateChanged(new DeviceStateChangedEvent(
            id, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "Live", "Vacuum", pushed.CanonicalState));

        sut.ReadingRows.OfType<ReadingControlRow>().Single(row => row.Key == Selected).ValueDisplay.Should().Be("Salon");
        sut.ReadingRows.OfType<ReadingControlRow>().Single(row => row.Key == Current).ValueDisplay.Should().Be("Salon");
    }

    [Fact]
    public void ApplyState_names_areas_through_the_naming_it_is_given()
    {
        var detail = Vacuum(Guid.NewGuid(), ["Kitchen"], current: "Kitchen");
        var naming = AreaNaming.From(detail.AvailabilityDescriptor, Labels(("Kitchen", "Kuchnia")));
        var result = DeviceControlRowBuilder.Build(detail, canControl: true, _ => Task.CompletedTask, naming);

        DeviceControlRowBuilder.ApplyState(result.Controls.Concat(result.Readings), Vacuum(detail.Id, [], current: "11002").CanonicalState, naming);

        Reading(result, Current).Should().Be("Unnamed area 2");
    }

    [Fact]
    public async Task The_detail_screen_shows_the_fetched_labels()
    {
        var id = Guid.NewGuid();
        var api = new FakeReeveApiClient
        {
            DeviceHandler = (_, _) => Task.FromResult(Vacuum(id, ["Kitchen", "11001"], current: "11001")),
            AreaLabelsHandler = (_, _) => Task.FromResult(new DeviceAreaLabelsResponse(Labels(("11001", "Salon")))),
        };
        var sut = new DeviceDetailViewModel(api, new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(api));

        await sut.LoadAsync(id);

        sut.ReadingRows.OfType<ReadingControlRow>().Single(row => row.Key == Selected).ValueDisplay.Should().Be("Kitchen, Salon");
        sut.ReadingRows.OfType<ReadingControlRow>().Single(row => row.Key == Current).ValueDisplay.Should().Be("Salon");
    }

    [Fact]
    public async Task A_failed_label_fetch_leaves_the_devices_own_names_and_still_loads_the_device()
    {
        var id = Guid.NewGuid();
        var api = new FakeReeveApiClient
        {
            DeviceHandler = (_, _) => Task.FromResult(Vacuum(id, ["Kitchen", "11001"], current: "Kitchen")),
            AreaLabelsHandler = (_, _) => Task.FromException<DeviceAreaLabelsResponse>(new HttpRequestException("boom")),
        };
        var sut = new DeviceDetailViewModel(api, new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(api));

        await sut.LoadAsync(id);

        sut.IsUsingOfflineData.Should().BeFalse("a label failure must not flip a live device to its cached copy");
        sut.ReadingRows.OfType<ReadingControlRow>().Single(row => row.Key == Selected).ValueDisplay.Should().Be("Kitchen, Unnamed area 1");
        sut.ReadingRows.OfType<ReadingControlRow>().Single(row => row.Key == Current).ValueDisplay.Should().Be("Kitchen");
    }

    [Fact]
    public async Task A_device_with_no_areas_never_asks_for_labels()
    {
        var calls = 0;
        var api = new FakeReeveApiClient
        {
            AreaLabelsHandler = (_, _) => { calls++; return Task.FromResult(new DeviceAreaLabelsResponse(new Dictionary<string, string>())); },
        };
        var sut = new DeviceDetailViewModel(api, new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(api));

        await sut.LoadAsync(Guid.NewGuid());

        calls.Should().Be(0);
    }

    [Fact]
    public async Task Labels_of_one_vacuum_do_not_carry_over_to_the_next_device_loaded()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var failSecond = false;
        var api = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(Vacuum(id, ["Kitchen"])),
            AreaLabelsHandler = (_, _) => failSecond
                ? Task.FromException<DeviceAreaLabelsResponse>(new HttpRequestException("boom"))
                : Task.FromResult(new DeviceAreaLabelsResponse(Labels(("Kitchen", "Kuchnia")))),
        };
        var sut = new DeviceDetailViewModel(api, new FakeOfflineCacheStore(), new FakeNavigator(), new FakeDeviceUpdatesClient(), new ViewModeService(api));

        await sut.LoadAsync(first);
        failSecond = true;
        await sut.LoadAsync(second);

        sut.ReadingRows.OfType<ReadingControlRow>().Single(row => row.Key == Selected).ValueDisplay.Should().Be("Kitchen");
    }
}
