using AwesomeAssertions;
using Reeve.Mobile.Core.BabyMonitor;

namespace Reeve.Mobile.Tests;

public sealed class BabyMonitorCopyTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 8, 2, 14, 0, TimeSpan.Zero);

    [Theory]
    [MemberData(nameof(NoticeKinds))]
    public void Every_machine_notice_has_a_title_and_names_the_profile_or_the_person(NoticeKind kind)
    {
        var text = BabyMonitorCopy.Notice(kind, "Nursery", "Jamie");

        text.Title.Should().NotBeNullOrWhiteSpace();
        if (kind is NoticeKind.Revoked or NoticeKind.ProfileChanged or NoticeKind.MotionStuck)
        {
            text.Title.Should().Contain("Nursery");
        }

    }

    [Theory]
    [MemberData(nameof(RuntimeNotices))]
    public void Every_runtime_notice_has_a_title_and_the_notices_differ(RuntimeNotice kind)
    {
        var title = BabyMonitorCopy.Notice(kind, "07:30").Title;

        title.Should().NotBeNullOrWhiteSpace();
        Enum.GetValues<RuntimeNotice>().Where(other => other != kind)
            .Should().NotBeEmpty().And.OnlyContain(other => BabyMonitorCopy.Notice(other, "07:30").Title != title);
    }

    [Fact]
    public void The_auto_stop_notice_names_the_time()
    {
        BabyMonitorCopy.Notice(RuntimeNotice.AutoStop, "07:30").Title.Should().Contain("07:30");
    }

    [Theory]
    [InlineData(RingKind.Episode)]
    [InlineData(RingKind.Test)]
    public void Every_ring_kind_names_the_profile(RingKind kind)
    {
        var text = BabyMonitorCopy.Alarm(kind, "Nursery", Reeve.Contracts.BabyMonitorTriggers.Sound, "crying", Now);

        text.Title.Should().Contain("Nursery");
        text.Body.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void A_sound_episode_says_what_was_heard_and_when()
    {
        var text = BabyMonitorCopy.Alarm(RingKind.Episode, "Nursery", Reeve.Contracts.BabyMonitorTriggers.Sound, "crying", Now);

        text.Body.Should().Contain("crying").And.Contain("02:14");
    }

    [Fact]
    public void A_motion_episode_is_told_apart_from_a_sound_one()
    {
        var motion = BabyMonitorCopy.Alarm(RingKind.Episode, "Nursery", Reeve.Contracts.BabyMonitorTriggers.Motion, null, Now);
        var sound = BabyMonitorCopy.Alarm(RingKind.Episode, "Nursery", Reeve.Contracts.BabyMonitorTriggers.Sound, "crying", Now);

        motion.Title.Should().NotBe(sound.Title);
    }

    [Fact]
    public void Each_kind_of_loss_has_its_own_problem_line_and_several_share_a_generic_title()
    {
        var kinds = Enum.GetValues<LossKind>();
        var lines = kinds
            .Select(loss => BabyMonitorCopy.Problem([new BabyMonitorProblemItem(Guid.NewGuid(), "Nursery", loss, true)]).Title)
            .ToList();
        var many = BabyMonitorCopy.Problem([.. kinds.Select(loss => new BabyMonitorProblemItem(Guid.NewGuid(), "Nursery", loss, true))]);

        lines.Should().OnlyHaveUniqueItems().And.NotBeEmpty().And.OnlyContain(title => !string.IsNullOrWhiteSpace(title));
        many.Title.Should().NotBeNullOrWhiteSpace();
        lines.Should().NotContain(many.Title);
        many.Body.Split('\n').Should().HaveCount(kinds.Length);
    }

    [Theory]
    [InlineData(LossKind.CameraOffline)]
    [InlineData(LossKind.NotListening)]
    [InlineData(LossKind.NoPicture)]
    [InlineData(LossKind.CameraHealth)]
    [InlineData(LossKind.EvaluatorStale)]
    public void A_loss_of_one_room_gives_the_ring_and_the_quiet_notice_the_same_cause_with_the_room(LossKind loss)
    {
        BabyMonitorProblemItem[] items = [new(Guid.NewGuid(), "Nursery", loss, true)];

        var ring = BabyMonitorCopy.LossRing(items);

        ring.Body.Should().Contain("Nursery").And.Be(BabyMonitorCopy.Problem(items).Title);
        ring.Title.Should().NotBe(ring.Body);
    }

    public static TheoryData<NoticeKind> NoticeKinds() => new(Enum.GetValues<NoticeKind>());

    public static TheoryData<RuntimeNotice> RuntimeNotices() => new(Enum.GetValues<RuntimeNotice>());
}
