using AwesomeAssertions;
using Reeve.Infrastructure.Alerts.Delivery;

namespace Reeve.Infrastructure.Tests.Alerts;

public sealed class AlertDeliveryRetryPolicyTests
{
    [Fact]
    public void Every_attempt_that_may_be_retried_has_a_delay_and_the_delay_never_shrinks()
    {
        var retried = Enumerable.Range(1, 20).Where(attempt => !AlertDeliveryRetryPolicy.ShouldFail(attempt)).ToList();

        retried.Should().NotBeEmpty();
        var delays = retried.Select(AlertDeliveryRetryPolicy.BackoffForAttempt).ToList();
        delays.Should().NotBeEmpty().And.OnlyContain(delay => delay > TimeSpan.Zero);
        delays.Should().BeInAscendingOrder();
    }

    [Fact]
    public void Once_an_attempt_is_terminal_every_later_one_is_too()
    {
        var firstTerminal = Enumerable.Range(1, 20).First(AlertDeliveryRetryPolicy.ShouldFail);

        Enumerable.Range(firstTerminal, 20 - firstTerminal).Should().NotBeEmpty().And.OnlyContain(attempt => AlertDeliveryRetryPolicy.ShouldFail(attempt));
    }

    [Fact]
    public void Error_text_is_capped_for_storage()
    {
        var error = new InvalidOperationException(new string('x', 3000));

        AlertDeliveryRetryPolicy.FormatError(error).Should().StartWith("InvalidOperationException: ").And.HaveLength(2000);
    }
}
