using System.Net;
using System.Text;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Android;
using Reeve.Mobile.Core.BabyMonitor;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Tests;

public sealed class SettingsAboutTests
{
    private static SettingsViewModel BuildSut(FakeReeveApiClient api, FakeSettingsService? settings = null) =>
        new(
            api,
            new FakeDialogService(),
            new FakeGeolocationService(),
            settings ?? new FakeSettingsService(),
            new FakeBiometricAuthenticator(),
            new FakeOnboardingApiClient(),
            new FakeAppVersionProvider(),
            new RecordingBabyMonitorSessions());

    private static SceneSummaryResponse Scene(Guid id, string name) =>
        new(id, name, Description: null, Icon: null, Color: null, IsEnabled: true, ActionCount: 2,
            LastActivatedAtUtc: null, CreatedAtUtc: DateTimeOffset.UnixEpoch, UpdatedAtUtc: DateTimeOffset.UnixEpoch);

    [Fact]
    public async Task About_shows_the_server_version_without_its_build_metadata()
    {
        var api = new FakeReeveApiClient { ServerVersionHandler = _ => Task.FromResult<string?>("7.3.0+4f2a1c") };
        var sut = BuildSut(api);

        await sut.InitializeAsync();

        sut.ServerVersion.Should().Be("7.3.0");
    }

    [Fact]
    public async Task About_says_Unavailable_when_the_server_does_not_answer_and_raises_no_alert()
    {
        var dialog = new FakeDialogService();
        var api = new FakeReeveApiClient { ServerVersionHandler = _ => throw new HttpRequestException("down") };
        var sut = new SettingsViewModel(
            api, dialog, new FakeGeolocationService(), new FakeSettingsService(), new FakeBiometricAuthenticator(),
            new FakeOnboardingApiClient(), new FakeAppVersionProvider(), new RecordingBabyMonitorSessions());

        await sut.InitializeAsync();

        sut.ServerVersion.Should().Be(ServerVersionLabel.Unavailable);
        dialog.Alerts.Should().BeEmpty("the version line is information, not a failure the user must handle");
    }

    [Fact]
    public async Task A_version_read_that_times_out_reads_Unavailable_and_does_not_throw()
    {
        var api = new FakeReeveApiClient
        {
            ServerVersionHandler = _ => Task.FromException<string?>(new TaskCanceledException("HttpClient.Timeout", new TimeoutException())),
        };
        var sut = BuildSut(api);

        var act = () => sut.InitializeAsync();

        await act.Should().NotThrowAsync();
        sut.ServerVersion.Should().Be(ServerVersionLabel.Unavailable);
        sut.ServerStatus.Should().Be(SettingsViewModel.ServerNotReachable);
    }

    [Fact]
    public async Task A_server_that_never_answers_the_version_read_gives_up_at_its_own_deadline()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 10, 9, 12, 0, 0, TimeSpan.Zero));
        var api = new FakeReeveApiClient
        {
            ServerVersionHandler = async token =>
            {
                await Task.Delay(Timeout.Infinite, token);
                return null;
            },
        };
        var sut = new SettingsViewModel(
            api, new FakeDialogService(), new FakeGeolocationService(), new FakeSettingsService(), new FakeBiometricAuthenticator(),
            new FakeOnboardingApiClient(), new FakeAppVersionProvider(), new RecordingBabyMonitorSessions(), timeProvider: clock);

        var init = sut.InitializeAsync();
        init.IsCompleted.Should().BeFalse("the read is still waiting");
        clock.Advance(SettingsViewModel.ServerVersionBudget + TimeSpan.FromSeconds(1));
        await init.WaitAsync(TimeSpan.FromSeconds(5));

        sut.ServerVersion.Should().Be(ServerVersionLabel.Unavailable);
        sut.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task The_server_line_says_Checking_until_read_then_Connected_when_the_server_answers()
    {
        var sut = BuildSut(new FakeReeveApiClient { ServerVersionHandler = _ => Task.FromResult<string?>("7.3.0") });
        sut.ServerStatus.Should().Be(SettingsViewModel.ServerVersionPending);
        sut.ServerStatusLight.Should().Be(ReadinessLight.Info);

        await sut.InitializeAsync();

        sut.ServerStatus.Should().Be(SettingsViewModel.ServerConnected);
        sut.ServerStatusLight.Should().Be(ReadinessLight.Green);
    }

    [Fact]
    public async Task While_the_read_is_in_flight_the_server_is_unknown_not_Not_reachable()
    {
        var release = new TaskCompletionSource<string?>();
        var sut = BuildSut(new FakeReeveApiClient { ServerVersionHandler = _ => release.Task });

        var init = sut.InitializeAsync();

        sut.ServerStatus.Should().Be(SettingsViewModel.ServerVersionPending);
        sut.ServerStatusLight.Should().Be(ReadinessLight.Info);
        sut.ServerVersion.Should().Be(SettingsViewModel.ServerVersionPending);
        release.SetResult("7.3.0");
        await init;
        sut.ServerStatus.Should().Be(SettingsViewModel.ServerConnected);
        sut.ServerVersion.Should().Be("7.3.0");
    }

    [Fact]
    public async Task A_server_that_answers_without_a_version_is_Connected_with_the_version_Unavailable()
    {
        var sut = BuildSut(new FakeReeveApiClient { ServerVersionHandler = _ => Task.FromResult<string?>(null) });

        await sut.InitializeAsync();

        sut.ServerStatus.Should().Be(SettingsViewModel.ServerConnected);
        sut.ServerStatusLight.Should().Be(ReadinessLight.Green);
        sut.ServerVersion.Should().Be(ServerVersionLabel.Unavailable);
    }

    [Theory]
    [InlineData(502, false)]
    [InlineData(503, false)]
    [InlineData(504, false)]
    [InlineData(401, true)]
    [InlineData(404, true)]
    public async Task A_gateway_error_reads_Not_reachable_but_a_client_error_reads_Connected(int status, bool connected)
    {
        var sut = BuildSut(new FakeReeveApiClient { ServerVersionHandler = _ => throw new ApiException(status, "answer") });

        await sut.InitializeAsync();

        sut.ServerStatus.Should().Be(connected ? SettingsViewModel.ServerConnected : SettingsViewModel.ServerNotReachable);
    }

    [Fact]
    public async Task A_refusal_still_means_the_server_is_connected_but_silence_does_not()
    {
        var refusing = BuildSut(new FakeReeveApiClient { ServerVersionHandler = _ => throw new ApiException(404, "not found") });
        await refusing.InitializeAsync();
        refusing.ServerStatus.Should().Be(SettingsViewModel.ServerConnected);
        refusing.ServerVersion.Should().Be(ServerVersionLabel.Unavailable);

        var silent = BuildSut(new FakeReeveApiClient { ServerVersionHandler = _ => throw new HttpRequestException("down") });
        await silent.InitializeAsync();
        silent.ServerStatus.Should().Be(SettingsViewModel.ServerNotReachable);
        silent.ServerStatusLight.Should().Be(ReadinessLight.Red);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("+build")]
    public void A_server_that_names_no_version_reads_Unavailable(string? answer)
        => ServerVersionLabel.Describe(answer).Should().Be(ServerVersionLabel.Unavailable);

    [Fact]
    public async Task The_system_theme_is_persisted_and_loaded_back()
    {
        var settings = new FakeSettingsService();
        var first = BuildSut(new FakeReeveApiClient(), settings);

        first.ThemePreference = AppThemePreference.System;
        var second = BuildSut(new FakeReeveApiClient(), settings);
        await second.InitializeAsync();

        second.ThemePreference.Should().Be(AppThemePreference.System);
    }

    [Theory]
    [InlineData(0, "None set")]
    [InlineData(1, "1 of 3 set · noc")]
    [InlineData(3, "3 of 3 set · noc, kino, sen")]
    public void The_scenes_row_counts_the_mapped_slots_and_names_them(int mapped, string expected)
    {
        string[] names = ["noc", "kino", "sen"];

        QuickSettingsSceneSummary.Describe(names.Take(mapped), 3).Should().Be(expected);
    }

    [Fact]
    public async Task The_scenes_row_follows_a_scene_assigned_to_a_slot()
    {
        var evening = Guid.NewGuid();
        var settings = new FakeSettingsService();
        await settings.SetSceneSlotAsync(2, evening);
        var api = new FakeReeveApiClient
        {
            ScenesHandler = _ => Task.FromResult<IReadOnlyCollection<SceneSummaryResponse>>(
                [Scene(evening, "Evening")]),
        };
        var sut = BuildSut(api, settings);

        await sut.InitializeAsync();

        sut.SceneSlotsSummary.Should().Be("1 of 3 set · Evening");
    }

    [Fact]
    public async Task The_scenes_row_opens_the_slot_list_and_a_slot_still_opens_its_own_picker()
    {
        var sut = BuildSut(new FakeReeveApiClient());
        var overview = 0;
        SceneSlotPickerViewModel? picker = null;
        sut.SceneSlotsOverviewRequested += () => overview++;
        sut.SceneSlotPickerRequested += requested => picker = requested;

        sut.OpenSceneSlotsCommand.Execute(null);
        await sut.SceneSlots[1].OpenCommand.ExecuteAsync(null);

        overview.Should().Be(1);
        picker!.Slot.Should().Be(2);
    }

    [Fact]
    public async Task The_version_is_read_from_the_api_status_route_and_a_dead_session_is_reported()
    {
        var session = new FakeSessionManager();
        using var handler = new RespondingHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        using var http = new HttpClient(handler);
        var client = new ReeveApiClient(http, session);

        var act = () => client.GetServerVersionAsync();

        await act.Should().ThrowAsync<ApiException>();
        handler.Paths.Should().Equal("/api/system/status");
        session.UnauthorizedNotifications.Should().Be(1);
    }

    [Fact]
    public async Task The_version_is_the_version_field_of_the_answer_among_the_other_status_fields()
    {
        using var handler = new RespondingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"statusLine":"All well","version":"7.3.0+4f2a1c","incomplete":[],"boxes":[]}""", Encoding.UTF8, "application/json"),
        });
        using var http = new HttpClient(handler);

        var version = await new ReeveApiClient(http, new FakeSessionManager()).GetServerVersionAsync();

        version.Should().Be("7.3.0+4f2a1c");
    }

    [Fact]
    public async Task A_web_page_answering_in_place_of_the_server_is_not_a_version()
    {
        using var handler = new RespondingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<!doctype html><html></html>", Encoding.UTF8, "text/html"),
        });
        using var http = new HttpClient(handler);

        var act = () => new ReeveApiClient(http, new FakeSessionManager()).GetServerVersionAsync();

        await act.Should().ThrowAsync<System.Text.Json.JsonException>();
    }

    private sealed class RespondingHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Paths.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(responder(request));
        }
    }
}
