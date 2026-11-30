using AwesomeAssertions;
using Reeve.Mobile.Core.Services.Onboarding;

namespace Reeve.Mobile.Tests;

public sealed class ConsentLifetimeTests
{
    private const int Base = 0x7A00;
    private const int Ok = -1;
    private const int Canceled = 0;

    private readonly ConsentLifetime<string> lifetime = new(Base);
    private readonly object activityA = new();

    private ConsentRequest<string> Launched(object? from = null)
    {
        var request = lifetime.Begin(CancellationToken.None)!;
        lifetime.TryLaunch(request, from ?? activityA, activityEnding: false).Should().BeTrue();
        return request;
    }

    [Fact]
    public async Task A_result_for_its_code_ends_it_and_is_handed_over()
    {
        var request = Launched();

        lifetime.Deliver(request.Code, Ok, "data").Should().BeTrue();

        var answer = await request.Answer;
        (answer.Kind, answer.ResultCode, answer.Data).Should().Be((ConsentAnswerKind.Delivered, Ok, "data"));
        lifetime.IsShowing.Should().BeFalse();
        lifetime.Begin(CancellationToken.None).Should().NotBeNull("nothing is outstanding any more");
    }

    [Fact]
    public async Task A_cancelled_result_is_delivered_as_cancelled()
    {
        var request = Launched();

        lifetime.Deliver(request.Code, Canceled, null);

        (await request.Answer).ResultCode.Should().Be(Canceled);
    }

    [Fact]
    public async Task The_launcher_destroyed_for_good_ends_it_as_abandoned_and_frees_the_next_request()
    {
        var request = Launched();

        lifetime.ActivityDestroyed(activityA, permanent: true);

        (await request.Answer).Kind.Should().Be(ConsentAnswerKind.Abandoned);
        lifetime.IsShowing.Should().BeFalse();
        lifetime.Begin(CancellationToken.None).Should().NotBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_launcher_destroyed_to_be_recreated_keeps_it_and_the_new_activity_gets_the_result(bool anotherActivityDiesFirst)
    {
        var request = Launched();
        if (anotherActivityDiesFirst)
        {
            lifetime.ActivityDestroyed(new object(), permanent: true);
        }

        lifetime.ActivityDestroyed(activityA, permanent: false);
        request.Answer.IsCompleted.Should().BeFalse();
        lifetime.IsShowing.Should().BeTrue("the screen is still up");

        var recreated = new object();
        lifetime.ActivityCreated(recreated, restored: true);
        lifetime.Deliver(request.Code, Ok, "data");

        (await request.Answer).Data.Should().Be("data");
    }

    [Fact]
    public async Task An_activity_created_while_the_launcher_is_alive_is_not_adopted()
    {
        var request = Launched();
        var unrelated = new object();
        lifetime.ActivityCreated(unrelated, restored: false);
        lifetime.ActivityCreated(unrelated, restored: true);

        lifetime.ActivityDestroyed(activityA, permanent: true);

        (await request.Answer).Kind.Should().Be(ConsentAnswerKind.Abandoned);
    }

    [Fact]
    public async Task A_fresh_activity_during_a_recreation_is_not_the_launcher_and_its_end_changes_nothing()
    {
        var request = Launched();
        lifetime.ActivityDestroyed(activityA, permanent: false);
        var fresh = new object();
        lifetime.ActivityCreated(fresh, restored: false);

        lifetime.ActivityDestroyed(fresh, permanent: true);

        request.Answer.IsCompleted.Should().BeFalse();
        var recreated = new object();
        lifetime.ActivityCreated(recreated, restored: true);
        lifetime.Deliver(request.Code, Ok, "data");
        (await request.Answer).Data.Should().Be("data");
    }

    [Fact]
    public async Task A_launcher_reclaimed_and_never_recreated_is_over_once_the_next_request_begins()
    {
        var request = Launched();
        lifetime.ActivityDestroyed(activityA, permanent: false);
        lifetime.ActivityCreated(new object(), restored: false);

        var next = lifetime.Begin(CancellationToken.None);

        next.Should().NotBeNull();
        (await request.Answer).Kind.Should().Be(ConsentAnswerKind.Abandoned);
    }

    [Fact]
    public async Task The_recreated_launcher_going_for_good_ends_it_as_abandoned()
    {
        var request = Launched();
        lifetime.ActivityDestroyed(activityA, permanent: false);
        var recreated = new object();
        lifetime.ActivityCreated(recreated, restored: true);

        lifetime.ActivityDestroyed(recreated, permanent: true);

        (await request.Answer).Kind.Should().Be(ConsentAnswerKind.Abandoned);
    }

    [Fact]
    public void A_launcher_that_is_already_ending_cannot_open_the_screen_and_nothing_stays_outstanding()
    {
        var request = lifetime.Begin(CancellationToken.None)!;

        lifetime.TryLaunch(request, activityA, activityEnding: true).Should().BeFalse();

        lifetime.IsShowing.Should().BeFalse();
        lifetime.Begin(CancellationToken.None).Should().NotBeNull();
    }

    [Fact]
    public void A_launch_that_fails_leaves_nothing_outstanding()
    {
        var request = Launched();

        lifetime.LaunchFailed(request);

        lifetime.IsShowing.Should().BeFalse();
        lifetime.Begin(CancellationToken.None).Should().NotBeNull();
    }

    [Fact]
    public async Task The_user_leaving_forgets_the_request_and_a_later_result_for_it_is_dropped()
    {
        using var cts = new CancellationTokenSource();
        var request = lifetime.Begin(cts.Token)!;
        lifetime.TryLaunch(request, activityA, activityEnding: false);

        await cts.CancelAsync();

        await FluentActions.Awaiting(() => request.Answer).Should().ThrowAsync<OperationCanceledException>();
        lifetime.IsShowing.Should().BeFalse();
        var next = Launched();
        lifetime.Deliver(request.Code, Ok, "stale").Should().BeTrue("the code is ours");
        next.Answer.IsCompleted.Should().BeFalse("a result for a forgotten request never reaches a newer one");
        lifetime.Deliver(next.Code, Ok, "fresh");
        (await next.Answer).Data.Should().Be("fresh");
    }

    [Fact]
    public async Task A_result_with_any_other_code_is_ignored()
    {
        var request = Launched();

        lifetime.Deliver(0x0C0D, Ok, "commissioning").Should().BeFalse("not ours");
        lifetime.Deliver(Base, Ok, "no code").Should().BeFalse();
        lifetime.Deliver(Base | 0xFF, Ok, "other launch").Should().BeTrue();

        request.Answer.IsCompleted.Should().BeFalse();
        lifetime.Deliver(request.Code, Ok, "mine");
        (await request.Answer).Data.Should().Be("mine");
    }

    [Fact]
    public void A_launch_while_one_is_outstanding_is_refused_not_stacked()
    {
        Launched();

        lifetime.Begin(CancellationToken.None).Should().BeNull();
    }

    [Fact]
    public async Task A_request_whose_screen_never_opened_is_replaced_by_the_next_and_cannot_launch()
    {
        var first = lifetime.Begin(CancellationToken.None)!;

        var second = lifetime.Begin(CancellationToken.None)!;

        await FluentActions.Awaiting(() => first.Answer).Should().ThrowAsync<OperationCanceledException>();
        lifetime.TryLaunch(first, activityA, activityEnding: false).Should().BeFalse();
        lifetime.TryLaunch(second, activityA, activityEnding: false).Should().BeTrue();
    }

    [Fact]
    public async Task Each_launch_has_its_own_code_so_a_late_result_cannot_complete_a_newer_request()
    {
        var first = Launched();
        lifetime.ActivityDestroyed(activityA, permanent: true);
        await first.Answer;
        lifetime.Release(first);
        var second = Launched();

        second.Code.Should().NotBe(first.Code);
        lifetime.Deliver(first.Code, Ok, "late");

        second.Answer.IsCompleted.Should().BeFalse();
    }
}
