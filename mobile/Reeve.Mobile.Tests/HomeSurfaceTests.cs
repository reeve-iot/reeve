using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.BabyMonitor;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.Household;
using Reeve.Mobile.Core.Scenes;

namespace Reeve.Mobile.Tests;

public sealed class HomeSurfaceTests
{
    private static DateTimeOffset At(int hour) => new(2026, 10, 29, hour, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(4, "Good night")]
    [InlineData(5, "Good morning")]
    [InlineData(11, "Good morning")]
    [InlineData(12, "Good afternoon")]
    [InlineData(17, "Good afternoon")]
    [InlineData(18, "Good evening")]
    [InlineData(21, "Good evening")]
    [InlineData(22, "Good night")]
    [InlineData(0, "Good night")]
    public void TheGreeting_followsTheHour(int hour, string expected) =>
        HomeGreeting.For(At(hour)).Should().Be(expected);

    private static IReadOnlyList<SceneChip> Chips(int count) =>
        [.. Enumerable.Range(1, count).Select(n => new SceneChip(Guid.NewGuid(), $"Scene {n}", false))];

    [Fact]
    public void Scenes_uptoTheLimit_allFit_andNoPlusNPillIsDrawn()
    {
        var split = SceneChipProjection.Split(Chips(SceneChipProjection.MaxVisible));

        split.Visible.Should().HaveCount(SceneChipProjection.MaxVisible);
        split.HasMore.Should().BeFalse();
        split.MoreLabel.Should().BeEmpty();
    }

    [Fact]
    public void Scenes_pastTheLimit_moveBehindAPillThatCountsExactlyTheOnesLeftOut()
    {
        var chips = Chips(9);

        var split = SceneChipProjection.Split(chips);

        split.Visible.Should().Equal(chips.Take(SceneChipProjection.MaxVisible));
        split.Hidden.Should().Equal(chips.Skip(SceneChipProjection.MaxVisible));
        split.MoreLabel.Should().Be("+3");
        split.Visible.Concat(split.Hidden).Should().Equal(chips, "no scene is lost between the pills and the sheet");
    }

    [Fact]
    public void Scenes_none_drawNothing()
    {
        var split = SceneChipProjection.Split([]);

        split.Visible.Should().BeEmpty();
        split.HasMore.Should().BeFalse();
    }

    private static BabyMonitorMyProfileResponse Room(string name) => new(Guid.NewGuid(), name, Guid.NewGuid(), "Cam", false, false);

    private static MonitorSessionView Session(string name, MonitorPhase phase) =>
        new(Guid.NewGuid(), name, phase, null, null, null, null, null, []);

    [Fact]
    public void TheMonitorRow_readsReadyForTheMembersRoom_inGreen()
    {
        var line = BabyMonitorEntryStatus.Describe([Room("Pokój dziecka")], []);

        line.Text.Should().Be("Ready · Pokój dziecka");
        line.Tone.Should().Be(TileTone.Ok);
    }

    [Fact]
    public void TheMonitorRow_countsRoomsWhenThereAreSeveral_andSaysNothingWithNone()
    {
        BabyMonitorEntryStatus.Describe([Room("A"), Room("B")], []).Text.Should().Be("Ready · 2 rooms");
        BabyMonitorEntryStatus.Describe([], []).Text.Should().BeEmpty();
    }

    [Fact]
    public void TheMonitorRow_followsTheMostUrgentSession()
    {
        var rooms = new[] { Room("Nursery"), Room("Guest") };

        var watching = BabyMonitorEntryStatus.Describe(rooms, [Session("Nursery", MonitorPhase.Active)]);
        watching.Text.Should().Be("Watching · Nursery");
        watching.Tone.Should().Be(TileTone.Ok);

        var lost = BabyMonitorEntryStatus.Describe(rooms, [Session("Nursery", MonitorPhase.Active), Session("Guest", MonitorPhase.ConnectionLost)]);
        lost.Text.Should().Be("Connection lost · Guest");
        lost.Tone.Should().Be(TileTone.Warn);

        var alarm = BabyMonitorEntryStatus.Describe(rooms, [Session("Nursery", MonitorPhase.Alarming), Session("Guest", MonitorPhase.ConnectionLost)]);
        alarm.Text.Should().Be("Alarm · Nursery");
        alarm.Tone.Should().Be(TileTone.Err);

        BabyMonitorEntryStatus.Describe(rooms, [Session("Nursery", MonitorPhase.Off)]).Text.Should().Be("Ready · 2 rooms");
    }
}
