using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Mobile.Core.Navigation;

namespace Reeve.Mobile.Tests;

public sealed class ExternalOpenRequestsTests
{
    private readonly FakeTimeProvider clock = new(DateTimeOffset.Parse("2026-10-30T12:00:00Z"));

    [Fact]
    public void A_fresh_request_opens_once()
    {
        var sut = new ExternalOpenRequests(clock);
        var ticket = sut.Admit(IntentDelivery.Fresh, carriesRequest: true);

        ticket.Should().NotBeNull();
        ticket!.TryConsume(hostOnScreen: true).Should().BeTrue();
        ticket.TryConsume(hostOnScreen: true).Should().BeFalse("a consumed request is gone");
    }

    [Fact]
    public void An_intent_without_a_request_opens_nothing_and_cancels_the_pending_one()
    {
        var sut = new ExternalOpenRequests(clock);
        var earlier = sut.Admit(IntentDelivery.Fresh, carriesRequest: true)!;

        sut.Admit(IntentDelivery.Fresh, carriesRequest: false).Should().BeNull();

        earlier.TryConsume(hostOnScreen: true).Should().BeFalse("the plain launch is what the user asked for last");
    }

    [Theory]
    [InlineData(IntentDelivery.RestoredActivity)]
    [InlineData(IntentDelivery.LaunchedFromHistory)]
    public void A_replayed_intent_opens_nothing(IntentDelivery delivery)
    {
        var sut = new ExternalOpenRequests(clock);

        sut.Admit(delivery, carriesRequest: true).Should().BeNull();
    }

    [Fact]
    public void A_replayed_intent_also_cancels_a_request_still_waiting()
    {
        var sut = new ExternalOpenRequests(clock);
        var earlier = sut.Admit(IntentDelivery.Fresh, carriesRequest: true)!;

        sut.Admit(IntentDelivery.RestoredActivity, carriesRequest: true);

        earlier.TryConsume(hostOnScreen: true).Should().BeFalse();
    }

    [Fact]
    public void A_stale_request_is_dropped_and_not_retried()
    {
        var sut = new ExternalOpenRequests(clock);
        var ticket = sut.Admit(IntentDelivery.Fresh, carriesRequest: true)!;

        clock.Advance(ExternalOpenRequests.MaxAge + TimeSpan.FromMilliseconds(1));

        ticket.TryConsume(hostOnScreen: true).Should().BeFalse();
        ticket.TryConsume(hostOnScreen: true).Should().BeFalse("a dropped request never comes back");
    }

    [Fact]
    public void A_request_just_inside_its_window_still_opens()
    {
        var sut = new ExternalOpenRequests(clock);
        var ticket = sut.Admit(IntentDelivery.Fresh, carriesRequest: true)!;

        clock.Advance(ExternalOpenRequests.MaxAge);

        ticket.TryConsume(hostOnScreen: true).Should().BeTrue();
    }

    [Fact]
    public void A_request_whose_host_is_off_screen_is_dropped_rather_than_parked()
    {
        var sut = new ExternalOpenRequests(clock);
        var ticket = sut.Admit(IntentDelivery.Fresh, carriesRequest: true)!;

        ticket.TryConsume(hostOnScreen: false).Should().BeFalse();
        ticket.TryConsume(hostOnScreen: true).Should().BeFalse("returning to the app later must not open it");
    }

    [Fact]
    public void Only_the_newest_of_two_requests_opens()
    {
        var sut = new ExternalOpenRequests(clock);
        var first = sut.Admit(IntentDelivery.Fresh, carriesRequest: true)!;
        var second = sut.Admit(IntentDelivery.Fresh, carriesRequest: true)!;

        first.TryConsume(hostOnScreen: true).Should().BeFalse();
        second.TryConsume(hostOnScreen: true).Should().BeTrue();
    }

    [Theory]
    [InlineData(false, false, IntentDelivery.Fresh)]
    [InlineData(true, false, IntentDelivery.RestoredActivity)]
    [InlineData(false, true, IntentDelivery.LaunchedFromHistory)]
    [InlineData(true, true, IntentDelivery.RestoredActivity)]
    public void A_delivery_is_fresh_only_when_it_is_neither_restored_nor_from_history(
        bool restored, bool fromHistory, IntentDelivery expected)
    {
        ExternalOpenRequests.Classify(restored, fromHistory).Should().Be(expected);

        var ticket = new ExternalOpenRequests(clock).Admit(expected, carriesRequest: true);
        (ticket is not null).Should().Be(expected == IntentDelivery.Fresh);
    }

    [Fact]
    public async Task A_slow_sign_in_does_not_age_the_request()
    {
        var sut = new ExternalOpenRequests(clock);
        var ticket = sut.Admit(IntentDelivery.Fresh, carriesRequest: true)!;
        var signedIn = new TaskCompletionSource();

        var waiting = ticket.WaitForHostAsync(signedIn.Task, _ => Task.CompletedTask);
        clock.Advance(TimeSpan.FromSeconds(90));
        signedIn.SetResult();

        (await waiting).Should().BeTrue();
        ticket.TryConsume(hostOnScreen: true).Should().BeTrue("the 15 s limit counts from sign-in, not from the tap");
    }

    [Fact]
    public async Task A_request_whose_window_never_comes_back_after_sign_in_is_dropped()
    {
        var sut = new ExternalOpenRequests(clock);
        var ticket = sut.Admit(IntentDelivery.Fresh, carriesRequest: true)!;

        var waiting = ticket.WaitForHostAsync(Task.CompletedTask, token => Task.Delay(Timeout.Infinite, token));
        clock.Advance(ExternalOpenRequests.MaxAge + TimeSpan.FromMilliseconds(1));

        (await waiting).Should().BeFalse();
        ticket.TryConsume(hostOnScreen: true).Should().BeFalse("the window came back too late to open");
    }

    [Fact]
    public async Task A_window_activated_in_time_after_sign_in_opens()
    {
        var sut = new ExternalOpenRequests(clock);
        var ticket = sut.Admit(IntentDelivery.Fresh, carriesRequest: true)!;
        var activated = new TaskCompletionSource();

        var waiting = ticket.WaitForHostAsync(Task.CompletedTask, _ => activated.Task);
        clock.Advance(ExternalOpenRequests.MaxAge - TimeSpan.FromSeconds(1));
        activated.SetResult();

        (await waiting).Should().BeTrue();
        ticket.TryConsume(hostOnScreen: true).Should().BeTrue();
    }

    [Fact]
    public async Task A_host_that_never_signs_in_is_given_up_on_under_one_budget()
    {
        var sut = new ExternalOpenRequests(clock);
        var ticket = sut.Admit(IntentDelivery.Fresh, carriesRequest: true)!;
        var activationAsked = false;

        var waiting = ticket.WaitForHostAsync(new TaskCompletionSource().Task, _ =>
        {
            activationAsked = true;
            return Task.CompletedTask;
        });
        clock.Advance(ExternalOpenRequests.HostWaitLimit + TimeSpan.FromMilliseconds(1));

        (await waiting).Should().BeFalse();
        activationAsked.Should().BeFalse("a request that never reached sign-in does not start a second wait");
    }

    [Fact]
    public void The_age_is_measured_on_the_monotonic_clock_alone()
    {
        var sut = new ExternalOpenRequests(new MonotonicOnly(clock));
        var inside = sut.Admit(IntentDelivery.Fresh, carriesRequest: true)!;
        clock.Advance(ExternalOpenRequests.MaxAge);
        inside.TryConsume(hostOnScreen: true).Should().BeTrue();

        var outside = sut.Admit(IntentDelivery.Fresh, carriesRequest: true)!;
        clock.Advance(ExternalOpenRequests.MaxAge + TimeSpan.FromMilliseconds(1));
        outside.TryConsume(hostOnScreen: true).Should().BeFalse();
    }

    [Fact]
    public async Task A_superseded_request_cannot_restart_its_clock_into_opening()
    {
        var sut = new ExternalOpenRequests(clock);
        var first = sut.Admit(IntentDelivery.Fresh, carriesRequest: true)!;
        var second = sut.Admit(IntentDelivery.Fresh, carriesRequest: true)!;

        await first.WaitForHostAsync(Task.CompletedTask, _ => Task.CompletedTask);

        first.TryConsume(hostOnScreen: true).Should().BeFalse();
        second.TryConsume(hostOnScreen: true).Should().BeTrue();
    }

    private sealed class MonotonicOnly(TimeProvider inner) : TimeProvider
    {
        public override long TimestampFrequency => inner.TimestampFrequency;

        public override long GetTimestamp() => inner.GetTimestamp();

        public override DateTimeOffset GetUtcNow() => throw new InvalidOperationException("wall clock read");
    }
}
