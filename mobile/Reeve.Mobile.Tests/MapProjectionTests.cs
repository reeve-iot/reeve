using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core;
using Reeve.Mobile.Core.Android;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.Navigation;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Tests;

public sealed class MapProjectionTests
{
    private static readonly GeoPoint Home = new(52.2297, 21.0122);

    [Fact]
    public void DistanceMetres_along_a_meridian_matches_the_known_great_circle_distance()
    {
        var a = new GeoPoint(0.0, 0.0);
        var b = new GeoPoint(1.0, 0.0);

        var distance = MapProjection.DistanceMetres(a, b);

        distance.Should().BeApproximately(111195.0, 111195.0 * 0.005);
    }

    [Fact]
    public void DistanceMetres_London_to_Paris_matches_the_known_distance()
    {
        var london = new GeoPoint(51.5074, -0.1278);
        var paris = new GeoPoint(48.8566, 2.3522);

        var distance = MapProjection.DistanceMetres(london, paris);

        distance.Should().BeApproximately(343500.0, 343500.0 * 0.005);
    }

    [Fact]
    public void IsHome_is_true_within_the_radius_and_false_outside()
    {
        var near = OffsetNorth(Home, 50.0);
        var far = OffsetNorth(Home, 3100.0);

        MapProjection.IsHome(near, Home, 100.0).Should().BeTrue();
        MapProjection.IsHome(far, Home, 100.0).Should().BeFalse();
    }

    [Fact]
    public async Task Admin_lists_every_family_member_with_their_names_and_locations()
    {
        var alexId = Guid.NewGuid();
        var samId = Guid.NewGuid();
        var api = new FakeReeveApiClient
        {
            GetHomeHandler = _ => Task.FromResult(HomeAt(Home, 100)),
            UsersHandler = _ => Task.FromResult<IReadOnlyCollection<AdminUserResponse>>(
            [
                Member(alexId, "Alex"),
                Member(samId, "Sam"),
            ]),
            LatestUserLocationsHandler = Fixes(
                LocationAt(alexId, Home, RecordedAt(Now)),
                LocationAt(samId, OffsetNorth(Home, 3100.0), RecordedAt(Now.AddMinutes(-12)))),
        };
        var sut = new MapViewModel(api, AdminSession(), FixedNow(Now));

        await sut.RefreshAsync(CancellationToken.None);

        sut.People.Should().HaveCount(2);
        sut.People.Select(p => p.Name).Should().BeEquivalentTo(["Alex", "Sam"]);
        sut.IsSelfOnly.Should().BeFalse();
        sut.People.Single(p => p.Name == "Alex").IsHome.Should().BeTrue();
        sut.People.Single(p => p.Name == "Sam").IsHome.Should().BeFalse();
    }

    [Fact]
    public async Task Member_with_locations_view_sees_everyone_who_shares_named_by_device_label_without_the_roster()
    {
        var selfId = Guid.NewGuid();
        var taylorId = Guid.NewGuid();
        var api = new FakeReeveApiClient
        {
            GetHomeHandler = _ => Task.FromResult(HomeAt(Home, 100)),
            UsersHandler = _ => throw new Exception("GetUsersAsync needs users.manage."),
            MyLatestDeviceLocationsHandler = _ => throw new Exception("The household feed already includes the caller."),
            LatestUserLocationsHandler = Fixes(
                HandsetAt(selfId, Home, RecordedAt(Now), "Robin — Pixel 8"),
                HandsetAt(taylorId, OffsetNorth(Home, 3100.0), RecordedAt(Now.AddMinutes(-3)), "Taylor — Pixel 9")),
        };
        var sut = new MapViewModel(api, SessionHolding(selfId, "Robin", "devices.view", "locations.view"), FixedNow(Now));

        await sut.RefreshAsync(CancellationToken.None);

        sut.IsSelfOnly.Should().BeFalse();
        sut.People.Select(p => p.Name).Should().BeEquivalentTo(["Robin — Pixel 8", "Taylor — Pixel 9"]);
        sut.People.Single(p => p.Name.StartsWith("Taylor")).Initial.Should().Be("T");
        sut.People.Single(p => p.Name.StartsWith("Taylor")).IsHome.Should().BeFalse();
        sut.Frame!.People.Should().HaveCount(2, "the map places the people the list names");
    }

    [Fact]
    public async Task Users_manage_alone_does_not_open_other_members_locations()
    {
        var selfId = Guid.NewGuid();
        var api = new FakeReeveApiClient
        {
            GetHomeHandler = _ => Task.FromResult(HomeAt(Home, 100)),
            UsersHandler = _ => throw new Exception("The household is not read without a location permission."),
            LatestUserLocationsHandler = _ => throw new Exception("users/latest would 403."),
            MyLatestDeviceLocationsHandler = Fixes(LocationAt(selfId, Home, RecordedAt(Now))),
        };
        var sut = new MapViewModel(api, SessionHolding(selfId, "Robin", "devices.view", "users.manage"), FixedNow(Now));

        await sut.RefreshAsync(CancellationToken.None);

        sut.IsSelfOnly.Should().BeTrue();
        sut.People.Should().ContainSingle().Which.Name.Should().Be("Robin");
    }

    [Fact]
    public async Task Non_admin_shows_self_only_with_a_note()
    {
        var selfId = Guid.NewGuid();
        var api = new FakeReeveApiClient
        {
            GetHomeHandler = _ => Task.FromResult(HomeAt(Home, 100)),
            UsersHandler = _ => throw new Exception("GetUsersAsync must not be called for a non-admin."),
            MyLatestDeviceLocationsHandler = Fixes(LocationAt(selfId, Home, RecordedAt(Now))),
        };
        var sut = new MapViewModel(api, MemberSession(selfId, "Robin"), FixedNow(Now));

        await sut.RefreshAsync(CancellationToken.None);

        sut.People.Should().ContainSingle();
        sut.People.Single().Name.Should().Be("Robin");
        sut.People.Single().Initial.Should().Be("R");
        sut.IsSelfOnly.Should().BeTrue();

        sut.NoteLine.Should().Be(PresenceWidgetSnapshot.SelfOnlyNote);
    }

    [Fact]
    public async Task Admin_whose_GetUsers_still_403s_still_sees_the_household_by_device_label()
    {
        var selfId = Guid.NewGuid();
        var api = new FakeReeveApiClient
        {
            GetHomeHandler = _ => Task.FromResult(HomeAt(Home, 100)),
            UsersHandler = _ => throw new Reeve.Mobile.Core.Services.ApiException(403, "Forbidden"),
            LatestUserLocationsHandler = Fixes(HandsetAt(selfId, Home, RecordedAt(Now), "Casey — Pixel 8")),
        };
        var sut = new MapViewModel(api, AdminSession(selfId, "Casey"), FixedNow(Now));

        await sut.RefreshAsync(CancellationToken.None);

        sut.People.Should().ContainSingle().Which.Name.Should().Be("Casey — Pixel 8");
        sut.IsSelfOnly.Should().BeFalse();
    }

    [Fact]
    public async Task No_home_configured_sets_HasHome_false_without_crashing()
    {
        var api = new FakeReeveApiClient
        {
            GetHomeHandler = _ => throw new Reeve.Mobile.Core.Services.ApiException(404, "No home configured."),
        };
        var sut = new MapViewModel(api, MemberSession(Guid.NewGuid(), "Jo"), FixedNow(Now));

        var act = async () => await sut.RefreshAsync(CancellationToken.None);

        await act.Should().NotThrowAsync();
        sut.HasHome.Should().BeFalse();
        sut.StatusMessage.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task A_home_without_a_location_shows_no_map_and_asks_for_the_location()
    {
        var api = new FakeReeveApiClient
        {
            GetHomeHandler = _ => Task.FromResult(HomeAt(Home, 100) with { Latitude = null, Longitude = null }),
        };
        var sut = new MapViewModel(api, MemberSession(Guid.NewGuid(), "Jo"), FixedNow(Now));

        await sut.RefreshAsync(CancellationToken.None);

        sut.HasHome.Should().BeFalse();
        sut.Frame.Should().BeNull();
        sut.StatusMessage.Should().Contain("location");
    }

    [Fact]
    public async Task Empty_roster_produces_the_nobody_sharing_message()
    {
        var api = new FakeReeveApiClient
        {
            GetHomeHandler = _ => Task.FromResult(HomeAt(Home, 100)),
            UsersHandler = _ => Task.FromResult<IReadOnlyCollection<AdminUserResponse>>([]),
        };
        var sut = new MapViewModel(api, AdminSession(), FixedNow(Now));

        await sut.RefreshAsync(CancellationToken.None);

        sut.People.Should().BeEmpty();
        sut.StatusMessage.Should().Be("Nobody is sharing their location yet.");
    }

    [Fact]
    public async Task Away_subtitle_uses_human_time_and_distance()
    {
        var selfId = Guid.NewGuid();
        var api = new FakeReeveApiClient
        {
            GetHomeHandler = _ => Task.FromResult(HomeAt(Home, 100)),
            MyLatestDeviceLocationsHandler = Fixes(
                LocationAt(selfId, OffsetNorth(Home, 3100.0), RecordedAt(Now.AddMinutes(-12)))),
        };
        var sut = new MapViewModel(api, MemberSession(selfId, "Robin"), FixedNow(Now));

        await sut.RefreshAsync(CancellationToken.None);

        sut.People.Single().SubtitleLine.Should().Be("12 min ago · 3.1 km away");
    }

    [Fact]
    public async Task Home_subtitle_reads_home_since_the_local_capture_time()
    {
        var selfId = Guid.NewGuid();
        var recorded = RecordedAt(Now.AddMinutes(-3));
        var api = new FakeReeveApiClient
        {
            GetHomeHandler = _ => Task.FromResult(HomeAt(Home, 100)),
            MyLatestDeviceLocationsHandler = Fixes(LocationAt(selfId, Home, recorded)),
        };
        var sut = new MapViewModel(api, MemberSession(selfId, "Robin"), FixedNow(Now));

        await sut.RefreshAsync(CancellationToken.None);

        var expectedHhmm = recorded.ToLocalTime().ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        sut.People.Single().SubtitleLine.Should().Be($"Home · since {expectedHhmm}");
    }

    [Fact]
    public async Task Subtitles_contain_no_banned_protocol_words()
    {
        var alexId = Guid.NewGuid();
        var samId = Guid.NewGuid();
        var api = new FakeReeveApiClient
        {
            GetHomeHandler = _ => Task.FromResult(HomeAt(Home, 100)),
            UsersHandler = _ => Task.FromResult<IReadOnlyCollection<AdminUserResponse>>(
            [
                Member(alexId, "Alex"),
                Member(samId, "Sam"),
            ]),
            LatestUserLocationsHandler = Fixes(
                LocationAt(alexId, Home, RecordedAt(Now)),
                LocationAt(samId, OffsetNorth(Home, 3100.0), RecordedAt(Now.AddMinutes(-12)))),
        };
        var sut = new MapViewModel(api, AdminSession(), FixedNow(Now));

        await sut.RefreshAsync(CancellationToken.None);

        string[] banned = ["entity", "node", "endpoint", "cluster", "source", "fresh", "stale",
            "unknown", "unavailable", "matter", "latency"];
        foreach (var row in sut.People)
        {
            row.SubtitleLine.Split(['·']).Length.Should().BeLessThanOrEqualTo(3, "at most three clauses");
            foreach (var word in banned)
            {
                row.SubtitleLine.ToLowerInvariant().Should().NotContain(word);
            }
        }
    }

    [Fact]
    public async Task A_failed_location_fetch_keeps_the_person_with_their_last_known_reading()
    {
        var selfId = Guid.NewGuid();
        var recorded = RecordedAt(Now.AddMinutes(-5));
        var throwNext = false;
        var api = new FakeReeveApiClient
        {
            GetHomeHandler = _ => Task.FromResult(HomeAt(Home, 100)),
            MyLatestDeviceLocationsHandler = _ => throwNext
                ? throw new Reeve.Mobile.Core.Services.ApiException(503, "Offline.")
                : Task.FromResult<IReadOnlyCollection<UserLocationResponse>>([LocationAt(selfId, Home, recorded)]),
        };
        var sut = new MapViewModel(api, MemberSession(selfId, "Robin"), FixedNow(Now));

        await sut.RefreshAsync(CancellationToken.None);
        sut.People.Should().ContainSingle();
        sut.IsUsingOfflineData.Should().BeFalse();

        throwNext = true;
        await sut.RefreshAsync(CancellationToken.None);

        sut.People.Should().ContainSingle("the person is never dropped when their fetch fails");
        sut.People.Single().Name.Should().Be("Robin");
        sut.IsUsingOfflineData.Should().BeTrue();
        sut.People.Single().CapturedLocalTime.Should().Be(recorded.ToLocalTime());
    }

    [Fact]
    public void Map_tab_exposes_an_InitializeCommand_the_host_invokes_on_first_select()
    {
        var selfId = Guid.NewGuid();
        var api = new FakeReeveApiClient
        {
            GetHomeHandler = _ => Task.FromResult(HomeAt(Home, 100)),
            MyLatestDeviceLocationsHandler = Fixes(LocationAt(selfId, Home, RecordedAt(Now))),
        };
        var sut = new MapViewModel(api, MemberSession(selfId, "Robin"), FixedNow(Now));

        var invoked = HostTabInitializer.TryInvokeInitialize(sut, out _);

        invoked.Should().BeTrue("the host must recognise the Map tab's InitializeCommand load surface");
        sut.People.Should().ContainSingle("selecting the Map tab must load the who-is-home roster");
        sut.People.Single().Name.Should().Be("Robin");
    }

    [Fact]
    public void Activating_the_Map_tab_signals_the_head_on_every_activation()
    {
        var selfId = Guid.NewGuid();
        var api = new FakeReeveApiClient
        {
            GetHomeHandler = _ => Task.FromResult(HomeAt(Home, 100)),
            MyLatestDeviceLocationsHandler = Fixes(LocationAt(selfId, Home, RecordedAt(Now))),
        };
        var sut = new MapViewModel(api, MemberSession(selfId, "Robin"), FixedNow(Now));

        sut.Should().BeAssignableTo<IHostTabActivation>(
            "the host reaches the Map tab on every activation ONLY through IHostTabActivation — the page's " +
            "OnAppearing never fires under the reparenting host");

        var activations = 0;
        sut.Activated += (_, _) => activations++;

        ((IHostTabActivation)sut).OnHostTabActivated();
        ((IHostTabActivation)sut).OnHostTabActivated();

        activations.Should().Be(2,
            "the palette can change between ANY two visits to the Map tab, so the signal must fire on every " +
            "activation instead of latching on the first");
    }

    [Fact]
    public async Task Local_time_is_computed_from_the_injected_time_zone_not_the_machine_zone()
    {
        var selfId = Guid.NewGuid();
        var recorded = new DateTimeOffset(2026, 7, 22, 12, 0, 0, TimeSpan.Zero);
        var plusFive = TimeZoneInfo.CreateCustomTimeZone("t+5", TimeSpan.FromHours(5), "t+5", "t+5");
        var api = new FakeReeveApiClient
        {
            GetHomeHandler = _ => Task.FromResult(HomeAt(Home, 100)),
            MyLatestDeviceLocationsHandler = Fixes(LocationAt(selfId, Home, recorded)),
        };
        var sut = new MapViewModel(api, MemberSession(selfId, "Robin"), new ZonedTimeProvider(Now, plusFive));

        await sut.RefreshAsync(CancellationToken.None);

        sut.People.Single().SubtitleLine.Should().Be("Home · since 17:00");
        sut.People.Single().CapturedLocalTime.Offset.Should().Be(TimeSpan.FromHours(5));
    }

    [Fact]
    public async Task Publishes_a_frame_carrying_home_and_every_person_with_real_coordinates()
    {
        var alexId = Guid.NewGuid();
        var samId = Guid.NewGuid();
        var samPoint = OffsetNorth(Home, 3100.0);
        var api = new FakeReeveApiClient
        {
            GetHomeHandler = _ => Task.FromResult(HomeAt(Home, 100)),
            UsersHandler = _ => Task.FromResult<IReadOnlyCollection<AdminUserResponse>>(
            [
                Member(alexId, "Alex"),
                Member(samId, "Sam"),
            ]),
            LatestUserLocationsHandler = Fixes(
                LocationAt(alexId, Home, RecordedAt(Now)),
                LocationAt(samId, samPoint, RecordedAt(Now.AddMinutes(-12)))),
        };
        var sut = new MapViewModel(api, AdminSession(), FixedNow(Now));

        await sut.RefreshAsync(CancellationToken.None);

        sut.Frame.Should().NotBeNull();
        sut.Frame!.HomeLatitude.Should().Be(Home.Lat);
        sut.Frame.HomeLongitude.Should().Be(Home.Lon);
        sut.Frame.HomeRadiusMetres.Should().Be(100);
        sut.Frame.People.Should().HaveCount(2);

        var alex = sut.Frame.People.Single(person => person.Name == "Alex");
        alex.Latitude.Should().Be(Home.Lat);
        alex.Longitude.Should().Be(Home.Lon);
        alex.IsHome.Should().BeTrue();
        alex.Initial.Should().Be("A");
        alex.UserId.Should().Be(alexId.ToString());

        var sam = sut.Frame.People.Single(person => person.Name == "Sam");
        sam.Latitude.Should().Be(samPoint.Lat);
        sam.IsHome.Should().BeFalse();
    }

    [Fact]
    public async Task Publishes_no_frame_when_no_home_is_configured()
    {
        var api = new FakeReeveApiClient
        {
            GetHomeHandler = _ => throw new Exception("no home configured"),
        };
        var sut = new MapViewModel(api, AdminSession(), FixedNow(Now));

        await sut.RefreshAsync(CancellationToken.None);

        sut.HasHome.Should().BeFalse();
        sut.Frame.Should().BeNull("without a home there is nothing to centre the map on");
    }

    private static FakeReeveApiClient RosterWithAServiceAccount(Guid sharingId, Guid serviceId, string? viewMode)
        => new()
        {
            GetHomeHandler = _ => Task.FromResult(HomeAt(Home, 100)),
            MyPreferencesHandler = _ => Task.FromResult(new UserPreferencesResponse(
                [],
                viewMode is null
                    ? new Dictionary<string, object?>()
                    : new Dictionary<string, object?> { ["viewMode"] = viewMode })),
            UsersHandler = _ => Task.FromResult<IReadOnlyCollection<AdminUserResponse>>(
            [
                Member(sharingId, "Alex"),
                Member(serviceId, "IdP admin"),
            ]),
            LatestUserLocationsHandler = Fixes(LocationAt(sharingId, Home, RecordedAt(Now))),
        };

    [Fact]
    public async Task Basic_lists_only_people_who_share_a_location_and_hides_accounts_that_do_not()
    {
        var alexId = Guid.NewGuid();
        var sut = new MapViewModel(
            RosterWithAServiceAccount(alexId, Guid.NewGuid(), viewMode: null), AdminSession(), FixedNow(Now));

        await sut.RefreshAsync(CancellationToken.None);

        sut.People.Should().ContainSingle().Which.Name.Should().Be("Alex");
        sut.People.Single().IsSharing.Should().BeTrue();
        sut.Frame!.People.Should().ContainSingle();
    }

    [Fact]
    public async Task Advanced_also_lists_the_rest_of_the_roster_without_placing_them_on_the_map()
    {
        var sut = new MapViewModel(
            RosterWithAServiceAccount(Guid.NewGuid(), Guid.NewGuid(), viewMode: "advanced"), AdminSession(), FixedNow(Now));

        await sut.RefreshAsync(CancellationToken.None);

        sut.People.Select(p => p.Name).Should().BeEquivalentTo(["Alex", "IdP admin"]);
        sut.People.Single(p => p.Name == "IdP admin").IsSharing.Should().BeFalse("it has reported no location");
        sut.Frame!.People.Should().ContainSingle("a person with no coordinates cannot be placed on a map");
    }

    [Fact]
    public async Task Nobody_sharing_in_basic_reads_as_the_empty_state_not_as_a_roster_of_strangers()
    {
        var ghostId = Guid.NewGuid();
        var api = new FakeReeveApiClient
        {
            GetHomeHandler = _ => Task.FromResult(HomeAt(Home, 100)),
            UsersHandler = _ => Task.FromResult<IReadOnlyCollection<AdminUserResponse>>([Member(ghostId, "Ghost")]),
            LatestUserLocationsHandler = Fixes(),
        };
        var sut = new MapViewModel(api, AdminSession(), FixedNow(Now));

        await sut.RefreshAsync(CancellationToken.None);

        sut.People.Should().BeEmpty();
        sut.StatusMessage.Should().Be("Nobody is sharing their location yet.");
        sut.Frame!.People.Should().BeEmpty();
        sut.HasHome.Should().BeTrue("the map still has its centre");
    }

    [Fact]
    public async Task A_failed_first_read_says_locations_cannot_be_loaded_instead_of_claiming_nobody_shares()
    {
        var api = new FakeReeveApiClient
        {
            GetHomeHandler = _ => Task.FromResult(HomeAt(Home, 100)),
            UsersHandler = _ => Task.FromResult<IReadOnlyCollection<AdminUserResponse>>([Member(Guid.NewGuid(), "Ghost")]),
            LatestUserLocationsHandler = _ => throw new Exception("no route"),
        };
        var sut = new MapViewModel(api, AdminSession(), FixedNow(Now));

        await sut.RefreshAsync(CancellationToken.None);

        sut.People.Should().BeEmpty();
        sut.StatusMessage.Should().Be("Locations can't be loaded right now.");
        sut.IsUsingOfflineData.Should().BeTrue();
    }

    [Fact]
    public async Task Selecting_a_person_on_the_map_records_them_and_ignores_a_stranger()
    {
        var alexId = Guid.NewGuid();
        var api = new FakeReeveApiClient
        {
            GetHomeHandler = _ => Task.FromResult(HomeAt(Home, 100)),
            UsersHandler = _ => Task.FromResult<IReadOnlyCollection<AdminUserResponse>>(
            [
                Member(alexId, "Alex"),
            ]),
            LatestUserLocationsHandler = Fixes(LocationAt(alexId, Home, RecordedAt(Now))),
        };
        var sut = new MapViewModel(api, AdminSession(), FixedNow(Now));
        await sut.RefreshAsync(CancellationToken.None);

        var placed = sut.Frame!.People.Single(person => person.UserId == alexId.ToString());

        sut.SelectDevice(placed.DeviceId);
        sut.SelectedDeviceId.Should().Be(placed.DeviceId);

        sut.SelectDevice(Guid.NewGuid().ToString());
        sut.SelectedDeviceId.Should().BeNull("a tap carrying an id we did not place must clear, not crash");
    }

    private static readonly DateTimeOffset Now = new(2026, 7, 22, 17, 40, 0, TimeSpan.Zero);

    private static DateTimeOffset RecordedAt(DateTimeOffset when) => when;

    private static GeoPoint OffsetNorth(GeoPoint from, double metres)
        => new(from.Lat + (metres / 111195.0), from.Lon);

    private static HomeResponse HomeAt(GeoPoint point, double radiusMetres)
        => new(Guid.NewGuid(), "My Home", point.Lat, point.Lon, radiusMetres, "Europe/Warsaw", Now);

    [Fact]
    public async Task One_person_carrying_two_handsets_gets_a_row_and_a_puck_each()
    {
        var selfId = Guid.NewGuid();
        var api = new FakeReeveApiClient
        {
            GetHomeHandler = _ => Task.FromResult(HomeAt(Home, 100)),
            UsersHandler = _ => throw new Exception("GetUsersAsync must not be called for a non-admin."),
            MyLatestDeviceLocationsHandler = Fixes(
                HandsetAt(selfId, Home, RecordedAt(Now), "Pixel 8"),
                HandsetAt(selfId, OffsetNorth(Home, 3100.0), RecordedAt(Now), "Pixel 10")),
        };
        var sut = new MapViewModel(api, MemberSession(selfId, "Robin"), FixedNow(Now));

        await sut.RefreshAsync(CancellationToken.None);

        sut.People.Should().HaveCount(2);
        sut.People.Select(row => row.DeviceLabel).Should().BeEquivalentTo(["Pixel 8", "Pixel 10"]);
        sut.People.Select(row => row.DeviceId).Should().OnlyHaveUniqueItems();
        sut.Frame!.People.Should().HaveCount(2);
        sut.People.Single(row => row.DeviceLabel == "Pixel 8").IsHome.Should().BeTrue();
        sut.People.Single(row => row.DeviceLabel == "Pixel 10").IsHome.Should().BeFalse();
    }

    [Fact]
    public async Task A_handset_the_viewer_hid_leaves_both_the_list_and_the_frame()
    {
        var selfId = Guid.NewGuid();
        var hidden = HandsetAt(selfId, OffsetNorth(Home, 3100.0), RecordedAt(Now), "Pixel 10");
        var api = new FakeReeveApiClient
        {
            GetHomeHandler = _ => Task.FromResult(HomeAt(Home, 100)),
            UsersHandler = _ => throw new Exception("GetUsersAsync must not be called for a non-admin."),
            MyLatestDeviceLocationsHandler = Fixes(
                HandsetAt(selfId, Home, RecordedAt(Now), "Pixel 8"), hidden),
        };
        var settings = new FakeSettingsService();
        await settings.SetPresenceDeviceHiddenAsync(MapViewModel.DeviceKeyFor(hidden), true);
        var sut = new MapViewModel(api, MemberSession(selfId, "Robin"), FixedNow(Now), settings);

        await sut.RefreshAsync(CancellationToken.None);

        sut.People.Should().HaveCount(2);
        sut.People.Single(row => row.IsHidden).DeviceLabel.Should().Be("Pixel 10");
        sut.Frame!.People.Should().ContainSingle()
            .Which.DeviceLabel.Should().Be("Pixel 8");
    }

    [Fact]
    public async Task Toggling_visibility_brings_a_hidden_handset_back()
    {
        var selfId = Guid.NewGuid();
        var second = HandsetAt(selfId, OffsetNorth(Home, 3100.0), RecordedAt(Now), "Pixel 10");
        var api = new FakeReeveApiClient
        {
            GetHomeHandler = _ => Task.FromResult(HomeAt(Home, 100)),
            UsersHandler = _ => throw new Exception("GetUsersAsync must not be called for a non-admin."),
            MyLatestDeviceLocationsHandler = Fixes(
                HandsetAt(selfId, Home, RecordedAt(Now), "Pixel 8"), second),
        };
        var settings = new FakeSettingsService();
        var sut = new MapViewModel(api, MemberSession(selfId, "Robin"), FixedNow(Now), settings);
        await sut.RefreshAsync(CancellationToken.None);

        await sut.ToggleDeviceVisibilityAsync(MapViewModel.DeviceKeyFor(second));
        sut.Frame!.People.Should().ContainSingle("hiding takes it off the map");
        sut.People.Should().HaveCount(2, "but never off the list, or Show would be unreachable");

        await sut.ToggleDeviceVisibilityAsync(MapViewModel.DeviceKeyFor(second));
        sut.Frame!.People.Should().HaveCount(2);
        sut.People.Should().NotBeEmpty().And.OnlyContain(row => !row.IsHidden);
    }

    private static UserLocationResponse LocationAt(Guid userId, GeoPoint point, DateTimeOffset recordedAt)
        => new(userId, point.Lat, point.Lon, null, null, null, null, recordedAt, DeviceKind.Phone, null);

    private static UserLocationResponse HandsetAt(Guid userId, GeoPoint point, DateTimeOffset recordedAt, string deviceName)
        => new(userId, point.Lat, point.Lon, null, null, null, null, recordedAt, DeviceKind.Phone,
            deviceName.ToLowerInvariant(), Guid.NewGuid(), deviceName);

    private static Func<CancellationToken, Task<IReadOnlyCollection<UserLocationResponse>>> Fixes(
        params UserLocationResponse[] fixes)
        => _ => Task.FromResult<IReadOnlyCollection<UserLocationResponse>>(fixes);

    private static AdminUserResponse Member(Guid id, string displayName)
        => new(id, displayName.ToLowerInvariant(), displayName, null, "Active", false, true, [], [], []);

    private static FakeSessionService AdminSession(Guid? id = null, string displayName = "Admin")
        => new()
        {
            CurrentUser = new CurrentUserResponse(
                id ?? Guid.NewGuid(), displayName.ToLowerInvariant(), displayName, null, false,
                ["Administrator"], ["devices.view", "devices.control", "users.manage", "home.manage"]),
        };

    private static FakeSessionService SessionHolding(Guid id, string displayName, params string[] permissions)
        => new()
        {
            CurrentUser = new CurrentUserResponse(
                id, displayName.ToLowerInvariant(), displayName, null, false, ["Member"], permissions),
        };

    private static FakeSessionService MemberSession(Guid id, string displayName)
        => new()
        {
            CurrentUser = new CurrentUserResponse(
                id, displayName.ToLowerInvariant(), displayName, null, false,
                ["Member"], ["devices.view", "devices.control"]),
        };

    private static TimeProvider FixedNow(DateTimeOffset now) => new FixedTimeProvider(now);

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class ZonedTimeProvider(DateTimeOffset now, TimeZoneInfo zone) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;

        public override TimeZoneInfo LocalTimeZone => zone;
    }
}
