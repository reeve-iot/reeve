using AwesomeAssertions;
using Reeve.Infrastructure.Helpers;
using Xunit;

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class HelperEvaluationWindowTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 23, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Debounce = TimeSpan.FromSeconds(10);

    private readonly HelperEvaluationWindow window = new();

    [Fact]
    public void Nothing_starts_without_a_request() => window.NextStart.Should().BeNull();

    [Fact]
    public void The_first_request_starts_at_once()
    {
        window.Request();

        window.NextStart.Should().BeBefore(Now);
    }

    [Fact]
    public void A_pass_answers_every_request_made_before_it()
    {
        window.Request();
        window.Request();
        window.Start(Now);
        window.End(Debounce);

        window.NextStart.Should().BeNull();
    }

    [Fact]
    public void A_request_within_the_window_starts_at_its_end()
    {
        Evaluate(Now);

        window.Request();
        window.Request();

        window.NextStart.Should().Be(Now + Debounce);
    }

    [Fact]
    public void A_request_during_a_pass_waits_for_the_pass_and_for_the_window_it_opened()
    {
        window.Request();
        window.Start(Now);

        window.Request();
        window.NextStart.Should().BeNull();
        window.End(Debounce);

        window.NextStart.Should().Be(Now + Debounce);
    }

    [Fact]
    public void Each_pass_opens_a_window_of_its_own()
    {
        Evaluate(Now);
        Evaluate(Now + Debounce);

        window.Request();

        window.NextStart.Should().Be(Now + (2 * Debounce));
    }

    [Fact]
    public void A_failed_pass_keeps_the_request_made_during_it_and_the_known_debounce()
    {
        Evaluate(Now);
        window.Request();
        window.Start(Now + Debounce);
        window.Request();

        window.End();

        window.NextStart.Should().Be(Now + (2 * Debounce));
    }

    private void Evaluate(DateTimeOffset at)
    {
        window.Request();
        window.Start(at);
        window.End(Debounce);
    }
}
