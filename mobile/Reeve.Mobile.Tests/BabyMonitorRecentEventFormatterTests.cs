using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.BabyMonitor;

namespace Reeve.Mobile.Tests;

public sealed class BabyMonitorRecentEventFormatterTests
{
    private static readonly DateTimeOffset Day = new(2026, 10, 9, 0, 0, 0, TimeSpan.Zero);

    private static BabyMonitorRecentEventResponse At(int hour, int minute, string kind, string? trigger = null, string? user = null)
        => new(Day.AddHours(hour).AddMinutes(minute), kind, trigger, null, null, user, null);

    private static IReadOnlyList<string> Lines(params BabyMonitorRecentEventResponse[] events)
        => BabyMonitorRecentEventFormatter.Lines(events, TimeZoneInfo.Utc);

    [Fact]
    public void Lines_are_newest_first_and_name_what_happened()
    {
        var lines = Lines(
            At(2, 14, BabyMonitorRecentEventKinds.EpisodeStarted, BabyMonitorTriggers.Sound),
            At(2, 31, BabyMonitorRecentEventKinds.Ended),
            At(3, 5, BabyMonitorRecentEventKinds.EpisodeStarted, BabyMonitorTriggers.Motion));

        lines.Should().Equal("03:05 movement", "02:31 calm again", "02:14 crying");
    }

    [Fact]
    public void An_acknowledgement_merges_into_the_episode_it_answered()
    {
        var lines = Lines(
            At(2, 14, BabyMonitorRecentEventKinds.EpisodeStarted, BabyMonitorTriggers.Sound),
            At(2, 16, BabyMonitorRecentEventKinds.Acknowledged, user: "Jamie"));

        lines.Should().Equal("02:14 crying — acknowledged by Jamie");
    }

    [Fact]
    public void An_acknowledgement_after_the_episode_ended_does_not_merge_into_it()
    {
        var lines = Lines(
            At(2, 14, BabyMonitorRecentEventKinds.EpisodeStarted, BabyMonitorTriggers.Sound),
            At(2, 20, BabyMonitorRecentEventKinds.Ended),
            At(2, 22, BabyMonitorRecentEventKinds.Acknowledged, user: "Jamie"));

        lines.Should().Equal("02:22 acknowledged by Jamie", "02:20 calm again", "02:14 crying");
    }

    [Fact]
    public void A_session_start_names_who_started_monitoring()
    {
        Lines(At(23, 0, BabyMonitorRecentEventKinds.SessionStarted, user: "Jamie")).Should().Equal("23:00 Jamie started monitoring");
    }

    [Fact]
    public void An_unknown_kind_is_skipped()
    {
        var lines = Lines(
            At(1, 0, "peer-lost"),
            At(1, 5, "something-new"),
            At(2, 14, BabyMonitorRecentEventKinds.EpisodeStarted, BabyMonitorTriggers.Sound));

        lines.Should().Equal("02:14 crying");
    }

    [Fact]
    public void Times_are_shown_in_the_zone_given()
    {
        var plusTwo = TimeZoneInfo.CreateCustomTimeZone("plus2", TimeSpan.FromHours(2), "plus2", "plus2");

        BabyMonitorRecentEventFormatter.Lines([At(2, 14, BabyMonitorRecentEventKinds.Ended)], plusTwo).Should().Equal("04:14 calm again");
    }

    [Fact]
    public void No_events_give_no_lines()
    {
        BabyMonitorRecentEventFormatter.Lines(null, TimeZoneInfo.Utc).Should().BeEmpty();
    }
}
