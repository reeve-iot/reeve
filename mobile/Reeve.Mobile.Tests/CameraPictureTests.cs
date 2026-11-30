using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Tests;

public sealed class CameraPictureTests
{
    private static readonly Guid Camera = Guid.Parse("11111111-2222-3333-4444-555555555555");

    private sealed class Stills : ICameraStills
    {
        public void Clear()
        {
        }

        public CameraStill? Answer { get; set; }

        public Exception? Throws { get; set; }

        public List<bool> Refreshes { get; } = [];

        public List<Guid> Forgotten { get; } = [];

        public void Forget(Guid cameraDeviceId) => Forgotten.Add(cameraDeviceId);

        public Task<CameraStill?> GetAsync(Guid cameraDeviceId, bool refresh, CancellationToken cancellationToken)
        {
            Refreshes.Add(refresh);
            return Throws is { } failure ? Task.FromException<CameraStill?>(failure) : Task.FromResult(Answer);
        }
    }

    private static readonly CameraStill Still = new([1, 2, 3], new DateTimeOffset(2026, 10, 30, 14, 2, 0, TimeSpan.Zero));

    private static async Task<(CameraPictureViewModel Picture, FakeTimeProvider Clock, Stills Stills)> Started(CameraStill? still = null)
    {
        var stills = new Stills { Answer = still };
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 30, 14, 5, 0, TimeSpan.Zero));
        var picture = new CameraPictureViewModel(stills, clock, TimeZoneInfo.Utc);
        picture.Begin(Camera, addressKnown: true);
        picture.NavigationSucceeded();
        await picture.StillLoaded;
        return (picture, clock, stills);
    }

    [Fact]
    public async Task A_camera_with_a_still_connects_over_the_still_and_says_when_it_was_taken()
    {
        var (picture, _, _) = await Started(Still);

        picture.State.Should().Be(CameraPictureState.Connecting);
        picture.ShowStill.Should().BeTrue();
        picture.ShowPlaceholder.Should().BeFalse();
        picture.StillCaption.Should().Be("Last picture 14:02");
        picture.ShowOverlay.Should().BeTrue("the page is never left to say what it likes while it connects");
    }

    [Fact]
    public async Task A_camera_without_a_still_shows_its_icon_and_never_an_image()
    {
        var (picture, _, _) = await Started(still: null);

        picture.HasStill.Should().BeFalse();
        picture.ShowStill.Should().BeFalse();
        picture.ShowPlaceholder.Should().BeTrue();
        picture.StillCaption.Should().BeEmpty();
    }

    [Fact]
    public async Task A_still_that_fails_to_load_is_a_camera_without_one()
    {
        var stills = new Stills { Throws = new HttpRequestException("down") };
        var picture = new CameraPictureViewModel(stills, new FakeTimeProvider(), TimeZoneInfo.Utc);

        picture.Begin(Camera, addressKnown: true);
        await picture.StillLoaded;

        picture.State.Should().Be(CameraPictureState.Connecting);
        picture.ShowPlaceholder.Should().BeTrue();
    }

    [Fact]
    public async Task A_playing_page_takes_the_box_and_the_app_draws_nothing_over_it()
    {
        var (picture, _, _) = await Started(Still);

        picture.Observe(CameraProbe.Live);

        picture.State.Should().Be(CameraPictureState.Live);
        picture.IsLive.Should().BeTrue();
        picture.ShowOverlay.Should().BeFalse();
        picture.ShowStill.Should().BeFalse();
        picture.ShowPlaceholder.Should().BeFalse();
        picture.StillCaption.Should().BeEmpty("a live picture is not captioned with an old one");
    }

    [Fact]
    public async Task A_page_that_shows_its_no_picture_message_is_cant_play()
    {
        var (picture, _, _) = await Started(Still);

        picture.Observe(CameraProbe.Failed);

        picture.State.Should().Be(CameraPictureState.CantPlay);
        picture.ShowCantPlay.Should().BeTrue();
        picture.ShowStill.Should().BeTrue("the still stays under the message");
        picture.CanRetry.Should().BeTrue();
        picture.HintText.Should().Be(CameraPictureViewModel.RetryText);
    }

    [Fact]
    public async Task A_page_still_connecting_after_the_budget_is_cant_play()
    {
        var (picture, clock, _) = await Started(Still);

        clock.Advance(CameraPictureViewModel.ConnectBudget - TimeSpan.FromSeconds(1));
        picture.Observe(CameraProbe.Connecting);
        picture.State.Should().Be(CameraPictureState.Connecting);

        clock.Advance(TimeSpan.FromSeconds(1));
        picture.Observe(CameraProbe.Connecting);
        picture.State.Should().Be(CameraPictureState.CantPlay);
    }

    [Fact]
    public async Task A_page_that_does_not_load_is_cant_play_at_once()
    {
        var (picture, _, _) = await Started(still: null);

        picture.NavigationFailed();

        picture.State.Should().Be(CameraPictureState.CantPlay);
        picture.ShowPlaceholder.Should().BeTrue();
    }

    [Fact]
    public async Task A_picture_that_stalls_returns_to_the_still_only_after_two_looks()
    {
        var (picture, _, _) = await Started(Still);
        picture.Observe(CameraProbe.Live);

        picture.Observe(CameraProbe.Connecting);
        picture.State.Should().Be(CameraPictureState.Live, "one redial is not a lost picture");

        picture.Observe(CameraProbe.Live);
        picture.Observe(CameraProbe.Connecting);
        picture.State.Should().Be(CameraPictureState.Live, "a good look in between starts the count over");

        picture.Observe(CameraProbe.Connecting);
        picture.State.Should().Be(CameraPictureState.Connecting);
        picture.ShowStill.Should().BeTrue();
    }

    [Fact]
    public async Task A_live_picture_that_fails_is_cant_play()
    {
        var (picture, _, _) = await Started(Still);
        picture.Observe(CameraProbe.Live);

        picture.Observe(CameraProbe.Failed);

        picture.State.Should().Be(CameraPictureState.CantPlay);
    }

    [Fact]
    public async Task Retry_refetches_the_still_and_restarts_the_budget()
    {
        var (picture, clock, stills) = await Started(Still);
        clock.Advance(CameraPictureViewModel.ConnectBudget);
        picture.Observe(CameraProbe.Connecting);

        picture.RetryCommand.Execute(null);
        await picture.StillLoaded;

        picture.State.Should().Be(CameraPictureState.Connecting);
        stills.Refreshes.Should().Equal(false, true);
        picture.Observe(CameraProbe.Connecting);
        picture.State.Should().Be(CameraPictureState.Connecting, "the budget counts from the retry, not from the first start");
    }

    [Fact]
    public async Task Retry_asks_the_head_to_reload_the_page_only_when_it_runs()
    {
        var (picture, _, _) = await Started(Still);
        var reloads = 0;
        picture.RetryRequested += (_, _) => reloads++;

        picture.RetryCommand.Execute(null);
        reloads.Should().Be(0, "a box that is still connecting has nothing to retry");

        picture.Observe(CameraProbe.Failed);
        picture.RetryCommand.Execute(null);
        reloads.Should().Be(1);
    }

    [Fact]
    public async Task Retry_does_nothing_while_the_picture_is_not_failed()
    {
        var (picture, _, stills) = await Started(Still);
        picture.RetryCommand.Execute(null);

        stills.Refreshes.Should().Equal(false);
        picture.State.Should().Be(CameraPictureState.Connecting);
    }

    [Fact]
    public async Task A_failed_refresh_keeps_the_older_still()
    {
        var (picture, _, stills) = await Started(Still);
        picture.Observe(CameraProbe.Failed);
        stills.Answer = null;

        picture.RetryCommand.Execute(null);
        await picture.StillLoaded;

        picture.HasStill.Should().BeTrue();
    }

    [Fact]
    public void A_camera_with_no_address_cant_play_and_has_nothing_to_retry()
    {
        var picture = new CameraPictureViewModel(new Stills(), new FakeTimeProvider(), TimeZoneInfo.Utc);

        picture.Begin(Camera, addressKnown: false);

        picture.State.Should().Be(CameraPictureState.CantPlay);
        picture.CanRetry.Should().BeFalse();
        picture.HintText.Should().Be(CameraPictureViewModel.NoAddressText);
    }

    [Fact]
    public async Task Beginning_the_same_camera_again_does_not_restart_it()
    {
        var (picture, _, stills) = await Started(Still);
        picture.Observe(CameraProbe.Live);

        picture.Begin(Camera, addressKnown: true);

        picture.State.Should().Be(CameraPictureState.Live);
        stills.Refreshes.Should().HaveCount(1);
    }

    [Fact]
    public async Task Another_camera_does_not_inherit_the_previous_cameras_still()
    {
        var (picture, _, stills) = await Started(Still);
        stills.Answer = null;

        picture.Begin(Guid.NewGuid(), addressKnown: true);
        await picture.StillLoaded;

        picture.HasStill.Should().BeFalse();
        picture.ShowPlaceholder.Should().BeTrue();
    }

    [Fact]
    public async Task Leaving_the_sheet_ends_the_picture()
    {
        var (picture, _, _) = await Started(Still);

        picture.Stop();

        picture.State.Should().Be(CameraPictureState.Idle);
        picture.ShowOverlay.Should().BeFalse();
        picture.HasStill.Should().BeFalse();
    }

    [Fact]
    public void A_camera_with_no_still_source_at_all_still_connects()
    {
        var picture = new CameraPictureViewModel(stills: null, new FakeTimeProvider(), TimeZoneInfo.Utc);

        picture.Begin(Camera, addressKnown: true);

        picture.State.Should().Be(CameraPictureState.Connecting);
        picture.ShowPlaceholder.Should().BeTrue();
    }

    [Fact]
    public async Task A_box_that_cant_play_keeps_looking_and_goes_live_when_the_page_recovers()
    {
        var (picture, _, _) = await Started(Still);
        picture.Observe(CameraProbe.Failed);
        picture.State.Should().Be(CameraPictureState.CantPlay);

        picture.Observe(CameraProbe.Connecting);
        picture.State.Should().Be(CameraPictureState.CantPlay, "a page still redialling is not a recovery");
        picture.Observe(CameraProbe.Live);

        picture.State.Should().Be(CameraPictureState.Live);
        picture.ShowOverlay.Should().BeFalse();
    }

    [Fact]
    public async Task A_page_that_plays_after_the_budget_ran_out_ends_cant_play()
    {
        var (picture, clock, _) = await Started(Still);
        clock.Advance(CameraPictureViewModel.ConnectBudget);
        picture.Tick();
        picture.State.Should().Be(CameraPictureState.CantPlay);

        picture.Observe(CameraProbe.Live);

        picture.State.Should().Be(CameraPictureState.Live);
    }

    [Fact]
    public async Task The_budget_runs_on_the_clock_even_when_the_page_never_answers()
    {
        var (picture, clock, _) = await Started(Still);

        clock.Advance(CameraPictureViewModel.ConnectBudget - TimeSpan.FromSeconds(1));
        picture.Tick();
        picture.State.Should().Be(CameraPictureState.Connecting);

        clock.Advance(TimeSpan.FromSeconds(1));
        picture.Tick();
        picture.State.Should().Be(CameraPictureState.CantPlay);
    }

    [Fact]
    public async Task A_retry_ignores_what_the_old_page_says_until_the_new_one_has_loaded()
    {
        var (picture, _, _) = await Started(Still);
        picture.Observe(CameraProbe.Failed);
        picture.RetryRequested += (_, _) => picture.NavigationStarting();
        picture.RetryCommand.Execute(null);

        picture.Observe(CameraProbe.Failed);
        picture.State.Should().Be(CameraPictureState.Connecting, "the old document is still the page until the navigation commits");

        picture.NavigationSucceeded();
        picture.Observe(CameraProbe.Live);
        picture.State.Should().Be(CameraPictureState.Live);
    }

    [Fact]
    public async Task Beginning_again_after_stop_restarts_the_same_camera()
    {
        var (picture, _, stills) = await Started(Still);
        picture.Stop();

        picture.Begin(Camera, addressKnown: true);
        await picture.StillLoaded;

        picture.State.Should().Be(CameraPictureState.Connecting);
        stills.Refreshes.Should().HaveCount(2);
        picture.HasStill.Should().BeTrue();
    }

    [Fact]
    public async Task A_still_that_arrives_after_stop_is_dropped()
    {
        var gate = new TaskCompletionSource<CameraStill?>();
        var picture = new CameraPictureViewModel(new GatedStills(gate.Task), new FakeTimeProvider(), TimeZoneInfo.Utc);
        picture.Begin(Camera, addressKnown: true);

        picture.Stop();
        gate.SetResult(Still);
        await picture.StillLoaded;

        picture.HasStill.Should().BeFalse();
        picture.State.Should().Be(CameraPictureState.Idle);
    }

    private sealed class GatedStills(Task<CameraStill?> answer) : ICameraStills
    {
        public void Clear()
        {
        }

        public Task<CameraStill?> GetAsync(Guid cameraDeviceId, bool refresh, CancellationToken cancellationToken) => answer;

        public void Forget(Guid cameraDeviceId)
        {
        }
    }

    [Fact]
    public async Task Livestream_privacy_hides_the_picture_with_no_still_asked_for_and_says_why()
    {
        var stills = new Stills { Answer = Still };
        var picture = new CameraPictureViewModel(stills, new FakeTimeProvider(), TimeZoneInfo.Utc);

        picture.Begin(Camera, addressKnown: true, CameraPrivacy.LivestreamPrivate);
        await picture.StillLoaded;

        picture.State.Should().Be(CameraPictureState.Hidden);
        picture.ShowHidden.Should().BeTrue();
        picture.HiddenText.Should().Be("Livestream privacy is on.");
        picture.HasStill.Should().BeFalse();
        picture.CanRetry.Should().BeFalse();
        stills.Refreshes.Should().BeEmpty("the server does not gate snapshots, so the client must not ask");
        picture.Observe(CameraProbe.Live);
        picture.State.Should().Be(CameraPictureState.Hidden);
    }

    [Fact]
    public async Task A_closed_shutter_shows_no_still_but_the_live_page_may_play()
    {
        var stills = new Stills { Answer = Still };
        var picture = new CameraPictureViewModel(stills, new FakeTimeProvider(), TimeZoneInfo.Utc);

        picture.Begin(Camera, addressKnown: true, CameraPrivacy.ShutterClosed);
        picture.NavigationSucceeded();
        await picture.StillLoaded;

        picture.State.Should().Be(CameraPictureState.Connecting);
        picture.HasStill.Should().BeFalse();
        stills.Refreshes.Should().BeEmpty();
        picture.Observe(CameraProbe.Live);
        picture.State.Should().Be(CameraPictureState.Live);
    }

    [Fact]
    public async Task Privacy_going_on_drops_the_frame_and_the_remembered_one()
    {
        var (picture, _, stills) = await Started(Still);
        picture.HasStill.Should().BeTrue();

        picture.Begin(Camera, addressKnown: true, CameraPrivacy.LivestreamPrivate);

        picture.HasStill.Should().BeFalse();
        picture.State.Should().Be(CameraPictureState.Hidden);
        stills.Forgotten.Should().Equal(Camera);
    }

    [Fact]
    public async Task Privacy_going_off_asks_for_a_fresh_still()
    {
        var stills = new Stills { Answer = Still };
        var picture = new CameraPictureViewModel(stills, new FakeTimeProvider(), TimeZoneInfo.Utc);
        picture.Begin(Camera, addressKnown: true, CameraPrivacy.LivestreamPrivate);

        picture.Begin(Camera, addressKnown: true, CameraPrivacy.None);
        await picture.StillLoaded;

        picture.State.Should().Be(CameraPictureState.Connecting);
        picture.HasStill.Should().BeTrue();
        stills.Refreshes.Should().Equal(false);
    }

    [Fact]
    public async Task A_state_push_with_the_same_privacy_does_not_restart_the_picture()
    {
        var (picture, _, stills) = await Started(Still);
        picture.Observe(CameraProbe.Live);

        picture.Begin(Camera, addressKnown: true, CameraPrivacy.None);

        picture.State.Should().Be(CameraPictureState.Live);
        stills.Refreshes.Should().Equal(false);
    }

    [Fact]
    public void Privacy_is_read_from_the_declared_toggles_and_a_missing_one_is_off()
    {
        static IReadOnlyDictionary<string, Reeve.Contracts.Devices.Canonical.CanonicalCapabilityStateValue?> State(params (string Key, bool On)[] toggles)
            => toggles.ToDictionary(
                t => t.Key,
                t => (Reeve.Contracts.Devices.Canonical.CanonicalCapabilityStateValue?)new Reeve.Contracts.Devices.Canonical.CanonicalCapabilityStateValue(
                    Reeve.Contracts.Devices.Canonical.CapabilityKind.Toggle, Toggle: t.On));

        CameraPrivacyRule.Of(null).Should().Be(CameraPrivacy.None);
        CameraPrivacyRule.Of(State()).Should().Be(CameraPrivacy.None, "not declared");
        CameraPrivacyRule.Of(State(("camera.privacyShutter", false), ("camera.livestreamPrivacy", false))).Should().Be(CameraPrivacy.None, "declared and off");
        CameraPrivacyRule.Of(State(("camera.privacyShutter", true))).Should().Be(CameraPrivacy.ShutterClosed);
        CameraPrivacyRule.Of(State(("camera.livestreamPrivacy", true))).Should().Be(CameraPrivacy.LivestreamPrivate);
        CameraPrivacyRule.Of(State(("camera.privacyShutter", true), ("camera.livestreamPrivacy", true))).Should().Be(CameraPrivacy.LivestreamPrivate);
    }

    [Theory]
    [InlineData("live", CameraProbe.Live)]
    [InlineData("\"live\"", CameraProbe.Live)]
    [InlineData(" \"Failed\" ", CameraProbe.Failed)]
    [InlineData("connecting", CameraProbe.Connecting)]
    [InlineData("unsupported", CameraProbe.Live)]
    [InlineData("null", CameraProbe.Connecting)]
    [InlineData("", CameraProbe.Connecting)]
    [InlineData(null, CameraProbe.Connecting)]
    public void The_pages_answer_is_read_whatever_way_the_webview_quotes_it(string? answer, CameraProbe expected)
        => CameraEmbed.ParseProbe(answer).Should().Be(expected);
}

public sealed class CameraStillCacheTests
{
    private static readonly Guid Camera = Guid.NewGuid();

    [Fact]
    public async Task One_fetch_serves_every_caller_while_the_still_is_fresh()
    {
        var source = new FakeRoomStillSource { Pictures = { [Camera] = [9] } };
        var clock = new FakeTimeProvider();
        var cache = new CameraStillCache(source, clock, new CameraPreviewRequests());

        var first = await cache.GetAsync(Camera, refresh: false, CancellationToken.None);
        clock.Advance(CameraStillCache.Fresh - TimeSpan.FromSeconds(1));
        var second = await cache.GetAsync(Camera, refresh: false, CancellationToken.None);

        source.Requests.Should().HaveCount(1);
        second.Should().BeSameAs(first);
        first!.Bytes.Should().Equal(9);
    }

    [Fact]
    public async Task A_stale_still_is_fetched_again()
    {
        var source = new FakeRoomStillSource { Pictures = { [Camera] = [9] } };
        var clock = new FakeTimeProvider();
        var cache = new CameraStillCache(source, clock, new CameraPreviewRequests());
        await cache.GetAsync(Camera, refresh: false, CancellationToken.None);

        clock.Advance(CameraStillCache.Fresh);
        await cache.GetAsync(Camera, refresh: false, CancellationToken.None);

        source.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_forgotten_camera_is_fetched_again_even_while_fresh()
    {
        var source = new FakeRoomStillSource { Pictures = { [Camera] = [9] } };
        var cache = new CameraStillCache(source, new FakeTimeProvider(), new CameraPreviewRequests());
        await cache.GetAsync(Camera, refresh: false, CancellationToken.None);

        cache.Forget(Camera);
        await cache.GetAsync(Camera, refresh: false, CancellationToken.None);

        source.Requests.Should().HaveCount(2, "a frame taken before a privacy change must not be served after it");
    }

    [Fact]
    public async Task Clearing_the_cache_makes_every_camera_fetch_again_even_while_fresh()
    {
        var other = Guid.NewGuid();
        var source = new FakeRoomStillSource { Pictures = { [Camera] = [9], [other] = [8] } };
        var cache = new CameraStillCache(source, new FakeTimeProvider(), new CameraPreviewRequests());
        await cache.GetAsync(Camera, refresh: false, CancellationToken.None);
        await cache.GetAsync(other, refresh: false, CancellationToken.None);

        cache.Clear();
        await cache.GetAsync(Camera, refresh: false, CancellationToken.None);
        await cache.GetAsync(other, refresh: false, CancellationToken.None);

        source.Requests.Should().HaveCount(4, "a still of one account must not be served to the next");
    }

    [Fact]
    public async Task A_fetch_that_was_cancelled_does_not_hold_the_cameras_entry()
    {
        var source = new FakeRoomStillSource { Pictures = { [Camera] = [9] }, Throws = new OperationCanceledException() };
        var cache = new CameraStillCache(source, new FakeTimeProvider(), new CameraPreviewRequests());
        var first = async () => await cache.GetAsync(Camera, refresh: false, CancellationToken.None);
        await first.Should().ThrowAsync<OperationCanceledException>();

        source.Throws = null;
        var again = await cache.GetAsync(Camera, refresh: false, CancellationToken.None);

        again.Should().NotBeNull();
    }

    [Fact]
    public async Task A_refresh_asks_again_even_while_fresh()
    {
        var source = new FakeRoomStillSource { Pictures = { [Camera] = [9] } };
        var cache = new CameraStillCache(source, new FakeTimeProvider(), new CameraPreviewRequests());
        await cache.GetAsync(Camera, refresh: false, CancellationToken.None);

        await cache.GetAsync(Camera, refresh: true, CancellationToken.None);

        source.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_camera_with_no_still_is_remembered_for_a_while_so_its_tile_does_not_keep_asking()
    {
        var source = new FakeRoomStillSource();
        var clock = new FakeTimeProvider();
        var cache = new CameraStillCache(source, clock, new CameraPreviewRequests());

        (await cache.GetAsync(Camera, refresh: false, CancellationToken.None)).Should().BeNull();
        clock.Advance(CameraStillCache.NoStillFor - TimeSpan.FromSeconds(1));
        (await cache.GetAsync(Camera, refresh: false, CancellationToken.None)).Should().BeNull();
        source.Requests.Should().HaveCount(1);

        clock.Advance(TimeSpan.FromSeconds(1));
        await cache.GetAsync(Camera, refresh: false, CancellationToken.None);
        source.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task Callers_arriving_during_a_fetch_share_it()
    {
        var gate = new TaskCompletionSource<byte[]?>();
        var source = new GatedSource(gate.Task);
        var cache = new CameraStillCache(source, new FakeTimeProvider(), new CameraPreviewRequests());

        var first = cache.GetAsync(Camera, refresh: false, CancellationToken.None);
        var second = cache.GetAsync(Camera, refresh: false, CancellationToken.None);
        gate.SetResult([1]);

        (await first)!.Bytes.Should().Equal(1);
        (await second)!.Bytes.Should().Equal(1);
        source.Calls.Should().Be(1);
    }

    [Fact]
    public async Task A_source_that_throws_is_no_still()
    {
        var source = new FakeRoomStillSource { Throws = new InvalidOperationException() };
        var cache = new CameraStillCache(source, new FakeTimeProvider(), new CameraPreviewRequests());

        (await cache.GetAsync(Camera, refresh: false, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task A_caller_that_gives_up_does_not_cancel_the_fetch_others_wait_on()
    {
        var gate = new TaskCompletionSource<byte[]?>();
        var cache = new CameraStillCache(new GatedSource(gate.Task), new FakeTimeProvider(), new CameraPreviewRequests());
        using var cancel = new CancellationTokenSource();

        var impatient = cache.GetAsync(Camera, refresh: false, cancel.Token);
        var patient = cache.GetAsync(Camera, refresh: false, CancellationToken.None);
        await cancel.CancelAsync();
        gate.SetResult([1]);

        await FluentActions.Awaiting(() => impatient).Should().ThrowAsync<OperationCanceledException>();
        (await patient)!.Bytes.Should().Equal(1);
    }

    [Fact]
    public async Task The_memory_is_bounded()
    {
        var source = new FakeRoomStillSource();
        var clock = new FakeTimeProvider();
        var cache = new CameraStillCache(source, clock, new CameraPreviewRequests());
        var cameras = Enumerable.Range(0, CameraStillCache.MaxEntries + 3).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var camera in cameras)
        {
            await cache.GetAsync(camera, refresh: false, CancellationToken.None);
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        source.Requests.Clear();
        await cache.GetAsync(cameras[0], refresh: false, CancellationToken.None);

        source.Requests.Should().HaveCount(1, "the oldest entry was dropped to stay within the limit");
    }

    private sealed class GatedSource(Task<byte[]?> answer) : Reeve.Mobile.Core.BabyMonitor.IRoomStillSource
    {
        public int Calls { get; private set; }

        public Task<byte[]?> GetAsync(Guid cameraDeviceId, CancellationToken cancellationToken)
        {
            Calls++;
            return answer;
        }
    }
}
