using AwesomeAssertions;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class BackgroundServiceNoticeTests
{
    [Theory]
    [InlineData(BackgroundJobs.Location)]
    [InlineData(BackgroundJobs.Location | BackgroundJobs.Delivery)]
    public void Location_is_named_in_the_title_whenever_it_runs(BackgroundJobs jobs) =>
        BackgroundServiceNotice.For(jobs).Title.Should().ContainEquivalentOf("location");

    [Fact]
    public void A_delivery_only_tile_does_not_claim_to_share_location() =>
        BackgroundServiceNotice.For(BackgroundJobs.Delivery).Title.Should().NotContainEquivalentOf("location");

    [Fact]
    public void Each_job_set_reads_differently()
    {
        var notices = new[] { BackgroundJobs.Location, BackgroundJobs.Delivery, BackgroundJobs.Location | BackgroundJobs.Delivery }
            .Select(BackgroundServiceNotice.For);

        notices.Distinct().Should().HaveCount(3, "a tile that reads the same for every set cannot tell the user what runs");
    }

    [Fact]
    public void Alerts_are_mentioned_whenever_delivery_runs()
    {
        BackgroundServiceNotice.For(BackgroundJobs.Delivery).Text.Should().ContainEquivalentOf("alert");
        BackgroundServiceNotice.For(BackgroundJobs.Location | BackgroundJobs.Delivery).Text.Should().ContainEquivalentOf("alert");
        BackgroundServiceNotice.For(BackgroundJobs.Location).Text.Should().NotContainEquivalentOf("alert");
    }
    public static TheoryData<BackgroundJobs> EveryJobSet()
    {
        var all = new TheoryData<BackgroundJobs>();
        for (var bits = 0; bits < 8; bits++)
        {
            all.Add((BackgroundJobs)bits);
        }

        return all;
    }

    [Theory]
    [MemberData(nameof(EveryJobSet))]
    public void Across_every_job_set_the_title_names_location_exactly_when_it_runs(BackgroundJobs jobs)
    {
        var title = BackgroundServiceNotice.For(jobs).Title;

        if (jobs.HasFlag(BackgroundJobs.Location))
        {
            title.Should().ContainEquivalentOf("location");
        }
        else
        {
            title.Should().NotContainEquivalentOf("location");
        }
    }

    [Theory]
    [MemberData(nameof(EveryJobSet))]
    public void Every_set_with_the_baby_monitor_says_so(BackgroundJobs jobs)
    {
        if (!jobs.HasFlag(BackgroundJobs.BabyMonitor))
        {
            return;
        }

        var notice = BackgroundServiceNotice.For(jobs);

        $"{notice.Title} {notice.Text}".Should().ContainEquivalentOf("monitor");
    }
}
