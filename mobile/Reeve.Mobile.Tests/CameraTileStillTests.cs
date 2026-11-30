using AwesomeAssertions;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Tests;

public sealed class CameraTileStillTests
{
    private static readonly Guid Camera = Guid.Parse("11111111-2222-3333-4444-555555555555");

    private static readonly CameraStill Still = new([1, 2, 3], new DateTimeOffset(2026, 10, 30, 14, 2, 0, TimeSpan.Zero));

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

        public TaskCompletionSource<CameraStill?>? Gate { get; set; }

        public Task<CameraStill?> GetAsync(Guid cameraDeviceId, bool refresh, CancellationToken cancellationToken)
        {
            Refreshes.Add(refresh);
            if (Gate is { } gate)
            {
                return gate.Task;
            }

            return Throws is { } failure ? Task.FromException<CameraStill?>(failure) : Task.FromResult(Answer);
        }
    }

    private static FakeSettingsService AutoOn() => new() { AutoPreviewCameras = true };

    private static DeviceTileState CameraTile(Guid id, bool offline = false, DeviceCategory category = DeviceCategory.Camera, bool hidden = false)
        => new(id, "Cam", category, "IconCamera", TileTone.None, default, default, 0, false, 1, false, null,
            offline ? "Offline" : "Live", false, offline, PictureHidden: hidden);

    [Fact]
    public async Task A_reachable_camera_tile_shows_its_last_still()
    {
        var tile = new CameraTileStill(new Stills { Answer = Still }, AutoOn(), new CameraPreviewRequests());
        tile.Bind(CameraTile(Camera));
        await tile.Settled;

        tile.HasStill.Should().BeTrue();
        tile.Bytes.Should().Equal(Still.Bytes);
    }

    [Fact]
    public async Task A_camera_tile_with_no_still_keeps_its_icon()
    {
        var tile = new CameraTileStill(new Stills { Answer = null }, AutoOn(), new CameraPreviewRequests());
        tile.Bind(CameraTile(Camera));
        await tile.Settled;

        tile.HasStill.Should().BeFalse();
    }

    [Fact]
    public async Task A_tile_that_is_offline_or_not_a_camera_never_asks_for_a_still()
    {
        var stills = new Stills { Answer = Still };
        var tile = new CameraTileStill(stills, AutoOn(), new CameraPreviewRequests());

        tile.Bind(CameraTile(Camera, offline: true));
        await tile.Settled;
        tile.Bind(CameraTile(Camera, category: DeviceCategory.Light));
        await tile.Settled;

        stills.Refreshes.Should().BeEmpty();
        tile.HasStill.Should().BeFalse();
    }

    [Fact]
    public async Task A_camera_tile_without_a_still_source_keeps_its_icon()
    {
        var tile = new CameraTileStill(null, AutoOn(), new CameraPreviewRequests());
        tile.Bind(CameraTile(Camera));
        await tile.Settled;

        tile.HasStill.Should().BeFalse();
    }

    [Fact]
    public async Task A_camera_that_goes_offline_drops_its_old_picture()
    {
        var tile = new CameraTileStill(new Stills { Answer = Still }, AutoOn(), new CameraPreviewRequests());
        tile.Bind(CameraTile(Camera));
        await tile.Settled;

        tile.Bind(CameraTile(Camera, offline: true));

        tile.HasStill.Should().BeFalse();
    }

    [Fact]
    public async Task A_tile_recycled_for_another_camera_never_shows_the_first_ones_picture()
    {
        var stills = new Stills { Answer = Still };
        var tile = new CameraTileStill(stills, AutoOn(), new CameraPreviewRequests());
        tile.Bind(CameraTile(Camera));
        await tile.Settled;

        stills.Answer = null;
        tile.Bind(CameraTile(Guid.NewGuid()));
        await tile.Settled;

        tile.HasStill.Should().BeFalse();
    }

    [Fact]
    public async Task A_state_push_for_the_same_camera_keeps_the_picture_while_it_asks_again()
    {
        var stills = new Stills { Answer = Still };
        var tile = new CameraTileStill(stills, AutoOn(), new CameraPreviewRequests());
        tile.Bind(CameraTile(Camera));
        await tile.Settled;

        stills.Answer = null;
        tile.Bind(CameraTile(Camera));
        await tile.Settled;

        tile.HasStill.Should().BeTrue("a failed look is not a reason to blank a tile that had a picture");
    }

    [Fact]
    public async Task A_still_that_fails_or_is_cancelled_is_no_still_and_throws_nothing()
    {
        var stills = new Stills { Throws = new OperationCanceledException() };
        var tile = new CameraTileStill(stills, AutoOn(), new CameraPreviewRequests());

        tile.Bind(CameraTile(Camera));
        await tile.Settled;

        tile.HasStill.Should().BeFalse();
    }

    [Fact]
    public async Task A_camera_with_privacy_on_shows_no_still_and_never_asks_for_one()
    {
        var stills = new Stills { Answer = Still };
        var tile = new CameraTileStill(stills, AutoOn(), new CameraPreviewRequests());

        tile.Bind(CameraTile(Camera, hidden: true));
        await tile.Settled;

        tile.HasStill.Should().BeFalse();
        stills.Refreshes.Should().BeEmpty();
    }

    [Fact]
    public async Task Privacy_going_on_removes_the_picture_a_tile_was_showing_and_forgets_it()
    {
        var stills = new Stills { Answer = Still };
        var tile = new CameraTileStill(stills, AutoOn(), new CameraPreviewRequests());
        tile.Bind(CameraTile(Camera));
        await tile.Settled;

        tile.Bind(CameraTile(Camera, hidden: true));

        tile.HasStill.Should().BeFalse();
        stills.Forgotten.Should().Equal(Camera);
    }

    [Fact]
    public async Task With_auto_preview_off_a_camera_tile_asks_for_nothing_until_Show_preview()
    {
        var stills = new Stills { Answer = Still };
        var tile = new CameraTileStill(stills, new FakeSettingsService(), new CameraPreviewRequests());

        tile.Bind(CameraTile(Camera));
        await tile.Settled;
        stills.Refreshes.Should().BeEmpty();
        tile.HasStill.Should().BeFalse();
        tile.ShowsPreviewButton.Should().BeTrue();

        tile.ToggleCommand.Execute(null);
        await tile.Settled;

        stills.Refreshes.Should().ContainSingle();
        tile.HasStill.Should().BeTrue();
    }

    [Fact]
    public async Task With_auto_preview_on_the_tile_asks_on_appearance_and_offers_no_button()
    {
        var stills = new Stills { Answer = Still };
        var tile = new CameraTileStill(stills, AutoOn(), new CameraPreviewRequests());

        tile.Bind(CameraTile(Camera));
        await tile.Settled;

        stills.Refreshes.Should().ContainSingle();
        tile.ShowsPreviewButton.Should().BeFalse();
    }

    [Fact]
    public async Task Flipping_auto_preview_changes_a_tile_that_is_rebound()
    {
        var stills = new Stills { Answer = Still };
        var settings = new FakeSettingsService();
        var tile = new CameraTileStill(stills, settings, new CameraPreviewRequests());
        tile.Bind(CameraTile(Camera));
        await tile.Settled;
        stills.Refreshes.Should().BeEmpty();

        settings.AutoPreviewCameras = true;
        tile.Rebind();
        await tile.Settled;
        tile.HasStill.Should().BeTrue();

        settings.AutoPreviewCameras = false;
        tile.Rebind();
        await tile.Settled;
        tile.HasStill.Should().BeFalse();
    }

    [Fact]
    public async Task A_preview_the_user_started_survives_auto_preview_being_turned_off()
    {
        var settings = new FakeSettingsService { AutoPreviewCameras = true };
        var tile = new CameraTileStill(new Stills { Answer = Still }, settings, new CameraPreviewRequests());
        tile.Bind(CameraTile(Camera));
        await tile.Settled;
        settings.AutoPreviewCameras = false;
        tile.Rebind();
        await tile.Settled;
        tile.ToggleCommand.Execute(null);
        await tile.Settled;
        settings.AutoPreviewCameras = true;
        settings.AutoPreviewCameras = false;

        tile.Rebind();
        await tile.Settled;

        tile.HasStill.Should().BeTrue();
    }

    [Fact]
    public async Task Leaving_the_screen_drops_the_picture_and_coming_back_asks_again_for_a_requested_camera()
    {
        var stills = new Stills { Answer = Still };
        var tile = new CameraTileStill(stills, new FakeSettingsService(), new CameraPreviewRequests());
        tile.Bind(CameraTile(Camera));
        tile.ToggleCommand.Execute(null);
        await tile.Settled;

        tile.Release();
        tile.HasStill.Should().BeFalse();
        stills.Refreshes.Clear();
        tile.Rebind();
        await tile.Settled;

        tile.HasStill.Should().BeTrue();
        stills.Refreshes.Should().ContainSingle();
    }

    [Fact]
    public async Task A_rebuilt_tile_keeps_the_preview_the_user_asked_for()
    {
        var requests = new CameraPreviewRequests();
        var first = new CameraTileStill(new Stills { Answer = Still }, new FakeSettingsService(), requests);
        first.Bind(CameraTile(Camera));
        first.ToggleCommand.Execute(null);
        await first.Settled;

        var rebuilt = new CameraTileStill(new Stills { Answer = Still }, new FakeSettingsService(), requests);
        rebuilt.Bind(CameraTile(Camera));
        await rebuilt.Settled;

        rebuilt.HasStill.Should().BeTrue();
        rebuilt.PreviewButtonText.Should().Be("Hide preview");
    }

    [Fact]
    public async Task Hide_preview_works_while_the_picture_is_still_on_its_way()
    {
        var stills = new Stills { Gate = new TaskCompletionSource<CameraStill?>() };
        var tile = new CameraTileStill(stills, new FakeSettingsService(), new CameraPreviewRequests());
        tile.Bind(CameraTile(Camera));
        tile.ToggleCommand.Execute(null);
        var pending = tile.Settled;

        tile.ToggleCommand.CanExecute(null).Should().BeTrue();
        tile.ToggleCommand.Execute(null);
        stills.Gate.SetResult(Still);
        await pending;

        tile.HasStill.Should().BeFalse("a picture that arrives after Hide is not shown");
        tile.PreviewButtonText.Should().Be("Show preview");
    }

    [Fact]
    public async Task A_picture_that_arrives_after_the_tile_was_released_is_dropped()
    {
        var stills = new Stills { Gate = new TaskCompletionSource<CameraStill?>() };
        var tile = new CameraTileStill(stills, new FakeSettingsService(), new CameraPreviewRequests());
        tile.Bind(CameraTile(Camera));
        tile.ToggleCommand.Execute(null);
        var pending = tile.Settled;

        tile.Release();
        stills.Gate.SetResult(Still);
        await pending;

        tile.HasStill.Should().BeFalse();
    }

    [Fact]
    public async Task A_picture_that_arrives_after_privacy_went_on_is_dropped()
    {
        var stills = new Stills { Gate = new TaskCompletionSource<CameraStill?>() };
        var tile = new CameraTileStill(stills, new FakeSettingsService(), new CameraPreviewRequests());
        tile.Bind(CameraTile(Camera));
        tile.ToggleCommand.Execute(null);
        var pending = tile.Settled;

        tile.Bind(CameraTile(Camera, hidden: true));
        stills.Gate.SetResult(Still);
        await pending;

        tile.HasStill.Should().BeFalse();
    }

    [Fact]
    public async Task A_picture_that_arrives_after_the_tile_was_recycled_never_shows_on_the_other_camera()
    {
        var stills = new Stills { Gate = new TaskCompletionSource<CameraStill?>() };
        var tile = new CameraTileStill(stills, new FakeSettingsService(), new CameraPreviewRequests());
        tile.Bind(CameraTile(Camera));
        tile.ToggleCommand.Execute(null);
        var pending = tile.Settled;

        tile.Bind(CameraTile(Guid.NewGuid()));
        stills.Gate.SetResult(Still);
        await pending;
        await tile.Settled;

        tile.HasStill.Should().BeFalse();
        tile.Requested.Should().BeFalse();
    }

    [Fact]
    public async Task Hide_preview_puts_the_placeholder_back()
    {
        var tile = new CameraTileStill(new Stills { Answer = Still }, new FakeSettingsService(), new CameraPreviewRequests());
        tile.Bind(CameraTile(Camera));
        tile.ToggleCommand.Execute(null);
        await tile.Settled;

        tile.ToggleCommand.Execute(null);
        await tile.Settled;

        tile.HasStill.Should().BeFalse();
    }

    [Fact]
    public async Task A_camera_with_privacy_on_offers_no_preview_button()
    {
        var tile = new CameraTileStill(new Stills { Answer = Still }, new FakeSettingsService(), new CameraPreviewRequests());

        tile.Bind(CameraTile(Camera, hidden: true));
        await tile.Settled;

        tile.ShowsPreviewButton.Should().BeFalse();
        tile.ToggleCommand.Execute(null);
        await tile.Settled;
        tile.HasStill.Should().BeFalse();
    }

    [Fact]
    public async Task A_tile_recycled_for_another_camera_loses_the_first_ones_request()
    {
        var stills = new Stills { Answer = Still };
        var tile = new CameraTileStill(stills, new FakeSettingsService(), new CameraPreviewRequests());
        tile.Bind(CameraTile(Camera));
        tile.ToggleCommand.Execute(null);
        await tile.Settled;

        tile.Bind(CameraTile(Guid.NewGuid()));
        await tile.Settled;

        tile.Requested.Should().BeFalse();
        tile.HasStill.Should().BeFalse();
    }

    [Fact]
    public async Task A_placeholder_tile_takes_the_size_of_the_others_and_only_a_shown_picture_takes_the_preview_size()
    {
        var tile = new CameraTileStill(new Stills { Answer = Still }, new FakeSettingsService(), new CameraPreviewRequests());
        tile.Bind(CameraTile(Camera));
        await tile.Settled;
        tile.TileHeightRequest.Should().Be(CameraTileStill.UnsetHeight, "a placeholder is sized like every other tile");

        tile.ToggleCommand.Execute(null);
        await tile.Settled;
        tile.TileHeightRequest.Should().Be(CameraTileStill.PreviewTileHeight);

        tile.ToggleCommand.Execute(null);
        await tile.Settled;
        tile.TileHeightRequest.Should().Be(CameraTileStill.UnsetHeight, "Hide preview returns the tile, and its row, to normal");
    }

    [Fact]
    public async Task With_auto_preview_on_the_tile_has_the_preview_size_only_once_a_picture_is_there()
    {
        var stills = new Stills { Answer = null };
        var tile = new CameraTileStill(stills, AutoOn(), new CameraPreviewRequests());
        tile.Bind(CameraTile(Camera));
        await tile.Settled;
        tile.TileHeightRequest.Should().Be(CameraTileStill.UnsetHeight, "a camera with no picture keeps its icon at normal size");

        stills.Answer = Still;
        tile.Rebind();
        await tile.Settled;
        tile.TileHeightRequest.Should().Be(CameraTileStill.PreviewTileHeight);

        tile.Bind(CameraTile(Camera, hidden: true));
        tile.TileHeightRequest.Should().Be(CameraTileStill.UnsetHeight, "privacy withdraws the picture and the size with it");
    }

    [Fact]
    public async Task A_tile_that_leaves_the_screen_goes_back_to_normal_size()
    {
        var tile = new CameraTileStill(new Stills { Answer = Still }, AutoOn(), new CameraPreviewRequests());
        tile.Bind(CameraTile(Camera));
        await tile.Settled;

        tile.Release();

        tile.TileHeightRequest.Should().Be(CameraTileStill.UnsetHeight);
    }

    [Fact]
    public async Task A_change_of_tile_size_is_announced_so_the_row_measures_again()
    {
        var tile = new CameraTileStill(new Stills { Answer = Still }, AutoOn(), new CameraPreviewRequests());
        var announced = new List<string?>();
        tile.PropertyChanged += (_, e) => announced.Add(e.PropertyName);

        tile.Bind(CameraTile(Camera));
        await tile.Settled;

        announced.Should().Contain(nameof(CameraTileStill.TileHeightRequest));
    }
}
