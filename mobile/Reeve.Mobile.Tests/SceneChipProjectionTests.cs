using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Scenes;

namespace Reeve.Mobile.Tests;

public sealed class SceneChipProjectionTests
{
    private static readonly Guid Movie = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Bedtime = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid Away = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid Disabled = Guid.Parse("44444444-4444-4444-4444-444444444444");

    private static SceneSummaryResponse Scene(Guid id, string name, bool isEnabled = true, string? color = "#FF0000") =>
        new(
            Id: id,
            Name: name,
            Description: null,
            Icon: null,
            Color: color,
            IsEnabled: isEnabled,
            ActionCount: 3,
            LastActivatedAtUtc: null,
            CreatedAtUtc: DateTimeOffset.UnixEpoch,
            UpdatedAtUtc: DateTimeOffset.UnixEpoch);

    [Fact]
    public void Project_drops_disabled_scenes_orders_by_name_and_flags_the_running_scene()
    {
        var scenes = new[]
        {
            Scene(Movie, "Movie night"),
            Scene(Disabled, "Aardvark", isEnabled: false),
            Scene(Away, "Away"),
            Scene(Bedtime, "Bedtime"),
        };

        var chips = SceneChipProjection.Project(scenes, runningSceneId: Away);

        chips.Should().Equal(
            new SceneChip(Away, "Away", true),
            new SceneChip(Bedtime, "Bedtime", false),
            new SceneChip(Movie, "Movie night", false));
    }

    [Fact]
    public void Project_with_no_running_scene_marks_every_chip_not_running()
    {
        var chips = SceneChipProjection.Project(new[] { Scene(Movie, "Movie night"), Scene(Away, "Away") });

        chips.Should().NotBeEmpty().And.OnlyContain(c => !c.IsRunning);
    }

    [Fact]
    public void Project_ignores_color_two_scenes_differing_only_in_color_yield_identical_chips()
    {
        var red = SceneChipProjection.Project(new[] { Scene(Movie, "Movie night", color: "#FF0000") });
        var blue = SceneChipProjection.Project(new[] { Scene(Movie, "Movie night", color: "#0000FF") });

        blue.Should().Equal(red, "Color is ignored, so it can never influence a chip");
    }
}
