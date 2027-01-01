using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Android;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.Models;
using Reeve.Mobile.Core.Navigation;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class FavouritesWidgetSourceTests
{
    private const string HomeServer = "https://home.example.com";

    private static readonly DateTimeOffset Start = new(2026, 7, 25, 9, 0, 0, TimeSpan.Zero);
    private static readonly Guid LampId = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid SocketId = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002");
    private static readonly CurrentUserResponse Alex = TestData.DefaultUser;
    private static readonly CurrentUserResponse Sam = TestData.DefaultUser with { Id = Guid.NewGuid(), UserName = "sam" };

    [Fact]
    public async Task A_cold_start_without_the_server_shows_the_saved_favourites_as_an_offline_copy()
    {
        var phone = new Phone();
        await phone.UseSignedInAsync();
        phone.Clock.Advance(TimeSpan.FromHours(3));
        phone.Server.Mode = ServerMode.Unreachable;

        var snapshot = await phone.StartProcess().Widget.BuildAsync();

        snapshot.IsSignedOut.Should().BeFalse();
        Names(snapshot).Should().Equal("Lamp");
        snapshot.Cells.Should().OnlyContain(cell => cell.IsStale);
        snapshot.UpdatedLine.Should().Be("as of 09:00");
    }

    [Fact]
    public async Task A_cold_start_against_a_server_that_never_answers_stops_waiting_and_shows_the_saved_favourites()
    {
        var phone = new Phone();
        await phone.UseSignedInAsync();
        phone.Server.Mode = ServerMode.Silent;

        var building = phone.StartProcess().Widget.BuildAsync();
        building.IsCompleted.Should().BeFalse();
        phone.Clock.Advance(FavouritesWidgetSource.AnswerLimit);

        Names(await building).Should().Equal("Lamp");
    }

    [Fact]
    public async Task A_running_process_that_loses_the_server_keeps_the_favourites_as_an_offline_copy()
    {
        var phone = new Phone();
        var process = await phone.UseSignedInAsync();
        process.Updates.UnbrokenStream = null;
        phone.Server.Mode = ServerMode.Unreachable;
        phone.Clock.Advance(TimeSpan.FromMinutes(2));

        var snapshot = await process.Widget.BuildAsync();

        Names(snapshot).Should().Equal("Lamp");
        snapshot.Cells.Should().OnlyContain(cell => cell.IsStale);
        snapshot.UpdatedLine.Should().Be("as of 09:00");
    }

    [Fact]
    public async Task The_widget_is_not_marked_offline_while_the_server_answers()
    {
        var phone = new Phone();
        var process = await phone.UseSignedInAsync();

        var snapshot = await process.Widget.BuildAsync();

        Names(snapshot).Should().Equal("Lamp");
        snapshot.Cells.Should().OnlyContain(cell => !cell.IsStale);
    }

    [Fact]
    public async Task The_widget_is_live_again_once_the_server_answers()
    {
        var phone = new Phone();
        await phone.UseSignedInAsync();
        phone.Server.Mode = ServerMode.Unreachable;
        var process = phone.StartProcess();
        await process.Widget.BuildAsync();

        phone.Server.Mode = ServerMode.Online;
        phone.Server.Favourites = [SocketId];
        var snapshot = await process.Widget.BuildAsync();

        Names(snapshot).Should().Equal("Socket");
        snapshot.Cells.Should().OnlyContain(cell => !cell.IsStale);
    }

    [Fact]
    public async Task A_cold_start_the_server_refuses_shows_nothing_of_the_user_and_clears_the_copy()
    {
        var phone = new Phone();
        await phone.UseSignedInAsync();
        phone.Server.Mode = ServerMode.Refusing;

        var process = phone.StartProcess();
        var snapshot = await process.Widget.BuildAsync();
        await process.Coordinator.Completion;

        ShouldBeSignedOut(snapshot);
        ShouldHoldNothing(phone);
        phone.Server.Mode = ServerMode.Unreachable;
        ShouldBeSignedOut(await phone.StartProcess().Widget.BuildAsync());
    }

    [Fact]
    public async Task A_running_process_the_server_refuses_shows_nothing_of_the_user_and_clears_the_copy()
    {
        var phone = new Phone();
        var process = await phone.UseSignedInAsync();
        phone.Server.Mode = ServerMode.Refusing;

        var snapshot = await process.Widget.BuildAsync();
        await process.Coordinator.Completion;

        ShouldBeSignedOut(snapshot);
        ShouldBeSignedOut(process.Widget.GetForCollection(() => { }));
        ShouldHoldNothing(phone);
    }

    [Fact]
    public async Task A_sign_out_shows_nothing_of_the_user_now_or_after_an_offline_restart()
    {
        var phone = new Phone();
        var process = await phone.UseSignedInAsync();

        await process.Session.LogoutAsync();
        await process.Coordinator.Completion;

        ShouldBeSignedOut(process.Widget.GetForCollection(() => { }));
        ShouldBeSignedOut(await process.Widget.BuildAsync());
        ShouldHoldNothing(phone);
        phone.Server.Mode = ServerMode.Unreachable;
        ShouldBeSignedOut(await phone.StartProcess().Widget.BuildAsync());
    }

    [Fact]
    public async Task A_sign_out_while_the_favourites_are_being_saved_leaves_no_copy_behind()
    {
        var phone = new Phone();
        var process = await phone.UseSignedInAsync();
        phone.Cache.AfterFavouritesSaved = () =>
        {
            phone.Cache.AfterFavouritesSaved = null;
            var copy = phone.Cache.Favourites;
            process.Session.LogoutAsync().GetAwaiter().GetResult();
            phone.Cache.Favourites = copy;
        };

        var snapshot = await process.Widget.BuildAsync();

        ShouldBeSignedOut(snapshot);
        phone.Cache.Favourites.Should().BeNull();
    }

    [Fact]
    public async Task A_read_of_an_earlier_user_is_not_saved_over_the_current_users_cache()
    {
        var session = new FakeSessionService();
        var current = new FavouritesCopy(session.Identity()!, [LampId], [], ViewMode.Basic, Start);
        var cache = new FakeOfflineCacheStore { Favourites = current };
        var earlier = current with { Owner = current.Owner with { UserId = Guid.NewGuid() } };

        await new SavedFavourites(cache, session).KeepAsync(earlier);

        cache.Favourites.Should().BeSameAs(current);
    }

    [Fact]
    public async Task Another_user_signing_in_over_an_unconfirmed_session_drops_the_earlier_users_copy()
    {
        var phone = new Phone();
        await phone.UseSignedInAsync();
        phone.Server.Mode = ServerMode.Unreachable;
        var process = phone.StartProcess();
        Names(await process.Widget.BuildAsync()).Should().Equal("Lamp");

        phone.Server.User = Sam;
        phone.Server.Mode = ServerMode.OnlySignInWorks;
        await process.Session.LoginAsync("sam", "password");
        await process.Coordinator.Completion;

        process.Widget.GetForCollection(() => { }).Cells.Should().NotContain(cell => cell.Name == "Lamp");
        (await process.Widget.BuildAsync()).Cells.Should().BeEmpty();
        phone.Server.Mode = ServerMode.Unreachable;
        (await phone.StartProcess().Widget.BuildAsync()).Cells.Should().BeEmpty();
    }

    [Fact]
    public async Task A_copy_from_another_server_is_not_shown()
    {
        var phone = new Phone();
        await phone.UseSignedInAsync();
        phone.Config.Value = "https://other.example.com";
        phone.Server.Mode = ServerMode.Unreachable;

        (await phone.StartProcess().Widget.BuildAsync()).Cells.Should().BeEmpty();
    }

    [Fact]
    public async Task Without_a_copy_an_unreachable_server_is_named_instead_of_claiming_there_are_no_favourites()
    {
        var phone = new Phone();
        await phone.UseSignedInAsync();
        await phone.Cache.ClearAllAsync();
        phone.Server.Mode = ServerMode.Unreachable;

        var snapshot = await phone.StartProcess().Widget.BuildAsync();

        snapshot.IsSignedOut.Should().BeFalse();
        snapshot.EmptyMessage.Should().Be("Can't reach Reeve");
    }

    [Fact]
    public async Task A_user_without_favourites_is_still_told_so_offline()
    {
        var phone = new Phone();
        phone.Server.Favourites = [];
        await phone.UseSignedInAsync();
        phone.Server.Mode = ServerMode.Unreachable;

        (await phone.StartProcess().Widget.BuildAsync()).EmptyMessage.Should().Be("No favourites yet");
    }

    [Fact]
    public async Task The_copy_follows_what_the_widget_last_read_without_a_screen_being_opened()
    {
        var phone = new Phone();
        await phone.UseSignedInAsync();
        phone.Clock.Advance(TimeSpan.FromHours(5));
        phone.Server.LampIsOn = false;
        phone.Server.Favourites = [LampId, SocketId];
        await phone.StartProcess().Widget.BuildAsync();
        phone.Clock.Advance(TimeSpan.FromMinutes(1));
        phone.Server.Mode = ServerMode.Unreachable;

        var snapshot = await phone.StartProcess().Widget.BuildAsync();

        Names(snapshot).Should().Equal("Lamp", "Socket");
        snapshot.Cells[0].IsOn.Should().BeFalse();
        snapshot.UpdatedLine.Should().Be("as of 14:00");
    }

    [Fact]
    public async Task A_copy_from_an_earlier_day_says_which_day()
    {
        var phone = new Phone();
        await phone.UseSignedInAsync();
        phone.Clock.Advance(TimeSpan.FromDays(2));
        phone.Server.Mode = ServerMode.Unreachable;

        (await phone.StartProcess().Widget.BuildAsync()).UpdatedLine.Should().Be("as of 25 Jul, 09:00");
    }

    [Fact]
    public async Task The_copy_keeps_the_view_mode_it_was_read_in()
    {
        var phone = new Phone();
        phone.Server.ViewMode = "advanced";
        phone.Server.Favourites = [Presence.Id];
        await phone.UseSignedInAsync();
        phone.Server.Mode = ServerMode.Unreachable;

        Names(await phone.StartProcess().Widget.BuildAsync()).Should().Equal("Presence");
    }

    [Fact]
    public async Task A_collection_read_before_the_session_is_known_asks_for_a_build_and_does_not_ask_to_sign_in()
    {
        var phone = new Phone();
        await phone.UseSignedInAsync();
        var requested = 0;

        var snapshot = phone.StartProcess().Widget.GetForCollection(() => requested++);

        snapshot.IsSignedOut.Should().BeFalse();
        snapshot.Cells.Should().BeEmpty();
        requested.Should().Be(1);
    }

    private static IEnumerable<string> Names(FavouritesWidgetSnapshot snapshot) => snapshot.Cells.Select(cell => cell.Name);

    private static void ShouldBeSignedOut(FavouritesWidgetSnapshot snapshot)
    {
        snapshot.IsSignedOut.Should().BeTrue();
        snapshot.Cells.Should().ContainSingle().Which.IsSignInPrompt.Should().BeTrue();
    }

    private static void ShouldHoldNothing(Phone phone)
    {
        phone.Cache.Favourites.Should().BeNull();
    }

    private static TypedDeviceSummaryResponse Device(Guid id, string name, bool isOn = true) =>
        TestData.CreateTypedDeviceSummary(id, null, null, null, null) with
        {
            FriendlyName = name,
            CapturedAtUtc = Start.AddMinutes(-5),
            AvailabilityDescriptor = new CapabilityAvailabilityDescriptor(
                DeviceType.Light,
                [new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, true, "Power")]),
            CanonicalState = new Dictionary<string, CanonicalCapabilityStateValue?>
            {
                ["light.isOn"] = new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: isOn),
            },
        };

    private static readonly TypedDeviceSummaryResponse Presence =
        Device(Guid.Parse("aaaaaaaa-0000-0000-0000-000000000003"), "Presence") with { DeviceType = "Presence" };

    private enum ServerMode
    {
        Online,
        Unreachable,
        Silent,
        Refusing,
        OnlySignInWorks,
    }

    private sealed class Phone
    {
        public FakeTimeProvider Clock { get; } = new(Start);

        public FakeSecureTokenStorage Secrets { get; } = new();

        public FakeOfflineCacheStore Cache { get; } = new();

        public FakeApiConfigurationStore Config { get; } = new() { Value = HomeServer };

        public HomeServerStub Server { get; } = new();

        public Process StartProcess() => new(this);

        public async Task<Process> UseSignedInAsync()
        {
            var process = StartProcess();
            await process.Session.InitializeAsync();
            process.Cookies.Container.Add(new Uri(HomeServer), new Cookie(SessionCookieDefaults.CookieName, "session", "/"));
            await process.Session.LoginAsync("alex", "password");
            await process.Coordinator.Completion;
            await process.Widget.BuildAsync();
            return process;
        }
    }

    private sealed class Process
    {
        public Process(Phone phone)
        {
            Cookies = new CookieSessionStore(phone.Secrets);
            var auth = new FakeAuthApiClient
            {
                CurrentUserHandler = (_, cancellationToken) => phone.Server.CurrentUserAsync(cancellationToken),
                LoginHandler = (_, _, _) => Task.FromResult(new LoginClientResponse(false, false, null, phone.Server.User, null)),
            };
            Session = new SessionService(auth, phone.Config, Cookies, new ChallengeBinding());
            var api = new ReeveApiClient(new HttpClient(phone.Server), Session);
            var saved = new SavedFavourites(phone.Cache, Session);
            var viewModes = new ViewModeService(api, phone.Clock);
            Favourites = new FavouritesService(api, viewModes);
            Devices = new DeviceList(api, Session, Updates, new FakeMainThreadDispatcher(), phone.Clock);
            Widget = new FavouritesWidgetSource(
                Session, Favourites, saved, Devices, Updates, viewModes, phone.Clock);
            Coordinator = new SessionSurfaceCoordinator(
                Session,
                new RecordingBabyMonitorSessions(),
                new FakeCameraStills(),
                offlineCacheStore: phone.Cache,
                timeProvider: phone.Clock,
                savedFavourites: saved);
        }

        public CookieSessionStore Cookies { get; }

        public SessionService Session { get; }

        public FavouritesService Favourites { get; }

        public DeviceList Devices { get; }

        public FakeDeviceUpdatesClient Updates { get; } = new();

        public FavouritesWidgetSource Widget { get; }

        public SessionSurfaceCoordinator Coordinator { get; }
    }

    private sealed class HomeServerStub : HttpMessageHandler
    {
        public ServerMode Mode { get; set; }

        public CurrentUserResponse User { get; set; } = Alex;

        public List<Guid> Favourites { get; set; } = [LampId];

        public bool LampIsOn { get; set; } = true;

        public string ViewMode { get; set; } = "basic";

        public async Task<CurrentUserResponse> CurrentUserAsync(CancellationToken cancellationToken)
        {
            switch (Mode)
            {
                case ServerMode.Online:
                    return User;
                case ServerMode.Refusing:
                    throw new ApiException((int)HttpStatusCode.Unauthorized, "Unauthenticated");
                case ServerMode.Silent:
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    break;
            }

            throw new HttpRequestException("unreachable");
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            switch (Mode)
            {
                case ServerMode.Online:
                    return Answer(request);
                case ServerMode.Refusing:
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                case ServerMode.Silent:
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    break;
            }

            throw new HttpRequestException("unreachable");
        }

        private HttpResponseMessage Answer(HttpRequestMessage request)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/devices")
            {
                return Json(new[] { Device(LampId, "Lamp", LampIsOn), Device(SocketId, "Socket"), Presence });
            }

            return Json(new UserPreferencesResponse(Favourites, new Dictionary<string, object?> { ["viewMode"] = ViewMode }));
        }

        private static HttpResponseMessage Json<T>(T body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }
}
