using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Tests;

public sealed class ShutterEdgeTests
{
    private static readonly Guid Camera = Guid.Parse("11111111-2222-3333-4444-555555555555");

    [Theory]
    [InlineData(CameraPrivacy.None, CameraPrivacy.ShutterClosed)]
    [InlineData(CameraPrivacy.ShutterClosed, CameraPrivacy.None)]
    public void A_shutter_edge_on_an_open_sheet_still_reads_the_page(CameraPrivacy before, CameraPrivacy after)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 30, 14, 5, 0, TimeSpan.Zero));
        var picture = new CameraPictureViewModel(null, clock, TimeZoneInfo.Utc);
        picture.Begin(Camera, addressKnown: true, before);
        picture.NavigationSucceeded();
        picture.Observe(CameraProbe.Live);
        picture.State.Should().Be(CameraPictureState.Live);

        picture.Begin(Camera, addressKnown: true, after);
        picture.Observe(CameraProbe.Live);
        picture.Observe(CameraProbe.Live);

        picture.State.Should().Be(CameraPictureState.Live, "the page is still the one loaded and is playing");

        clock.Advance(CameraPictureViewModel.ConnectBudget + TimeSpan.FromSeconds(1));
        picture.Tick();
        picture.Observe(CameraProbe.Live);
        picture.State.Should().Be(CameraPictureState.Live, "a playing page must never end under Can't play");
    }

    private static CameraPictureViewModel Playing(CameraPrivacy privacy = CameraPrivacy.None)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 30, 14, 5, 0, TimeSpan.Zero));
        var picture = new CameraPictureViewModel(null, clock, TimeZoneInfo.Utc);
        picture.Begin(Camera, addressKnown: true, privacy);
        picture.NavigationSucceeded();
        picture.Observe(CameraProbe.Live);
        return picture;
    }

    [Fact]
    public void A_shutter_edge_on_a_box_that_cant_play_recovers_when_the_page_plays()
    {
        var picture = Playing();
        picture.Observe(CameraProbe.Failed);
        picture.State.Should().Be(CameraPictureState.CantPlay);

        picture.Begin(Camera, addressKnown: true, CameraPrivacy.ShutterClosed);
        picture.Observe(CameraProbe.Live);

        picture.State.Should().Be(CameraPictureState.Live);
    }

    [Fact]
    public void A_livestream_privacy_edge_hides_and_on_release_the_new_document_is_read_once_it_loads()
    {
        var picture = Playing();

        picture.Begin(Camera, addressKnown: true, CameraPrivacy.LivestreamPrivate);
        picture.NavigationStarting();
        picture.State.Should().Be(CameraPictureState.Hidden);

        picture.Begin(Camera, addressKnown: true, CameraPrivacy.None);
        picture.NavigationStarting();
        picture.Observe(CameraProbe.Live);
        picture.State.Should().Be(CameraPictureState.Connecting, "the new document has not loaded, so no answer is read yet");

        picture.NavigationSucceeded();
        picture.Observe(CameraProbe.Live);
        picture.State.Should().Be(CameraPictureState.Live);
    }

    [Fact]
    public void A_box_whose_new_document_never_loads_ends_in_cant_play()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 30, 14, 5, 0, TimeSpan.Zero));
        var picture = new CameraPictureViewModel(null, clock, TimeZoneInfo.Utc);
        picture.Begin(Camera, addressKnown: true);
        picture.NavigationStarting();

        clock.Advance(CameraPictureViewModel.ConnectBudget);
        picture.Tick();

        picture.State.Should().Be(CameraPictureState.CantPlay);
    }

    [Fact]
    public void A_retry_reads_nothing_from_the_old_document_until_the_new_one_loads_then_recovers()
    {
        var picture = Playing();
        picture.Observe(CameraProbe.Failed);
        picture.RetryRequested += (_, _) => picture.NavigationStarting();

        picture.RetryCommand.Execute(null);
        picture.Observe(CameraProbe.Live);
        picture.State.Should().Be(CameraPictureState.Connecting);

        picture.NavigationSucceeded();
        picture.Observe(CameraProbe.Live);
        picture.State.Should().Be(CameraPictureState.Live);
    }

    [Fact]
    public async Task A_shutter_edge_drops_the_frame_taken_before_it_without_leaving_live()
    {
        var clock = new FakeTimeProvider();
        var stills = new RecordingStills(new CameraStill([1, 2, 3], clock.GetUtcNow()));
        var picture = new CameraPictureViewModel(stills, clock, TimeZoneInfo.Utc);
        picture.Begin(Camera, addressKnown: true);
        picture.NavigationSucceeded();
        picture.Observe(CameraProbe.Live);
        await picture.StillLoaded;
        picture.HasStill.Should().BeTrue("a still was loaded before the edge");

        stills.HoldNext();
        picture.Begin(Camera, addressKnown: true, CameraPrivacy.ShutterClosed);

        picture.State.Should().Be(CameraPictureState.Live);
        picture.HasStill.Should().BeFalse("the frame taken before the edge is gone while its replacement is fetched");
        stills.Forgotten.Should().Equal(Camera);
    }

    private sealed class RecordingStills(CameraStill? answer) : ICameraStills
    {
        public void Clear()
        {
        }

        private TaskCompletionSource<CameraStill?>? held;

        public List<Guid> Forgotten { get; } = [];

        public void HoldNext() => held = new TaskCompletionSource<CameraStill?>();

        public Task<CameraStill?> GetAsync(Guid cameraDeviceId, bool refresh, CancellationToken cancellationToken)
            => held?.Task ?? Task.FromResult(answer);

        public void Forget(Guid cameraDeviceId) => Forgotten.Add(cameraDeviceId);
    }
}
