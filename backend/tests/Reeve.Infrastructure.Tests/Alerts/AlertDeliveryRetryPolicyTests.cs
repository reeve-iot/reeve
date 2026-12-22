using AwesomeAssertions;
using Reeve.Infrastructure.Alerts.Delivery;

namespace Reeve.Infrastructure.Tests.Alerts;

public sealed class AlertDeliveryRetryPolicyTests
{
    [Fact]
    public void Every_attempt_has_a_delay_and_the_delay_never_shrinks()
    {
        var delays = Enumerable.Range(1, 50).Select(AlertDeliveryRetryPolicy.BackoffForAttempt).ToList();
        delays.Should().NotBeEmpty().And.OnlyContain(delay => delay > TimeSpan.Zero);
        delays.Should().BeInAscendingOrder();
    }

    [Fact]
    public void Error_text_is_capped_for_storage()
    {
        var error = new InvalidOperationException(new string('x', 3000));

        AlertDeliveryRetryPolicy.FormatError(error).Should().StartWith("InvalidOperationException: ").And.HaveLength(2000);
    }
}
