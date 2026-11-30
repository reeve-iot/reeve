using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRecoveryBackoffTests
{
    private static readonly TimeSpan Sweep = TimeSpan.FromSeconds(60);
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public void The_first_retry_is_the_next_sweep_and_later_waits_double_up_to_the_cap()
    {
        var waits = Enumerable.Range(1, 8).Select(attempts => PluginRecoveryBackoff.DelayAfter(attempts, Sweep)).ToArray();

        waits[0].Should().Be(TimeSpan.Zero);
        waits.Zip(waits.Skip(1)).Should().NotBeEmpty().And.OnlyContain(pair => pair.Second >= pair.First);
        waits.Should().NotBeEmpty().And.OnlyContain(wait => wait <= PluginRecoveryBackoff.Cap);
        waits[^1].Should().Be(PluginRecoveryBackoff.Cap);
        (waits[2] - waits[1]).Should().Be(2 * (waits[1] - waits[0]));
    }

    [Fact]
    public void A_grant_change_starts_every_wait_over_but_a_repeated_refusal_stays_unreported()
    {
        var backoff = new PluginRecoveryBackoff();
        var id = Guid.NewGuid();
        backoff.RecordFailure(id, 1, Sweep, Now);
        backoff.RecordFailure(id, 1, Sweep, Now);
        backoff.IsNewRefusal(id, "compatibility.Blocked").Should().BeTrue();

        backoff.ResetAll();

        backoff.IsRetryDue(id, Now).Should().BeTrue();
        backoff.IsNewRefusal(id, "compatibility.Blocked").Should().BeFalse();
        backoff.IsNewRefusal(id, "reserved_plugin_type_id").Should().BeTrue();
    }

    [Fact]
    public void A_failed_start_is_not_due_until_its_wait_passes()
    {
        var backoff = new PluginRecoveryBackoff();
        var id = Guid.NewGuid();
        backoff.RecordFailure(id, 1, Sweep, Now);
        backoff.IsRetryDue(id, Now).Should().BeTrue("the first failure is retried by the next sweep");

        backoff.RecordFailure(id, 1, Sweep, Now);

        backoff.IsRetryDue(id, Now + Sweep - TimeSpan.FromSeconds(1)).Should().BeFalse();
        backoff.IsRetryDue(id, Now + Sweep).Should().BeTrue();
        backoff.IsRetryDue(Guid.NewGuid(), Now).Should().BeTrue("an instance that never failed is always due");
    }

    [Fact]
    public void A_row_past_the_revision_the_failing_start_read_starts_the_wait_over()
    {
        var backoff = new PluginRecoveryBackoff();
        var id = Guid.NewGuid();
        backoff.RecordFailure(id, 4, Sweep, Now);
        backoff.RecordFailure(id, 4, Sweep, Now);

        backoff.ResetIfBuiltBefore(id, 4);
        backoff.IsRetryDue(id, Now).Should().BeFalse("the row is the one the failing start read");

        backoff.ResetIfBuiltBefore(id, 5);
        backoff.IsRetryDue(id, Now).Should().BeTrue();
    }

    [Fact]
    public void A_start_that_failed_before_reading_its_row_is_not_reset_by_a_row_revision()
    {
        var backoff = new PluginRecoveryBackoff();
        var id = Guid.NewGuid();
        backoff.RecordFailure(id, null, Sweep, Now);
        backoff.RecordFailure(id, null, Sweep, Now);

        backoff.ResetIfBuiltBefore(id, 1);

        backoff.IsRetryDue(id, Now).Should().BeFalse();
    }

    [Fact]
    public void A_permission_grant_change_makes_every_backed_off_start_due_again()
    {
        var backoff = new PluginRecoveryBackoff();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        foreach (var id in new[] { first, second, first, second })
            backoff.RecordFailure(id, 1, Sweep, Now);
        backoff.RetryAt(first).Should().Be(Now + Sweep);

        backoff.ResetAll();

        backoff.IsRetryDue(first, Now).Should().BeTrue();
        backoff.IsRetryDue(second, Now).Should().BeTrue();
        backoff.RetryAt(first).Should().BeNull();
    }

    [Fact]
    public void A_refusal_is_new_only_when_its_reason_changes_or_after_a_reset()
    {
        var backoff = new PluginRecoveryBackoff();
        var id = Guid.NewGuid();

        backoff.IsNewRefusal(id, "blocked: host 9 outside 1-8").Should().BeTrue();
        backoff.IsNewRefusal(id, "blocked: host 9 outside 1-8").Should().BeFalse();
        backoff.IsNewRefusal(id, "blocked: host 9 outside 1-7").Should().BeTrue();
        backoff.IsNewRefusal(Guid.NewGuid(), "blocked: host 9 outside 1-7").Should().BeTrue();

        backoff.Reset(id);

        backoff.IsNewRefusal(id, "blocked: host 9 outside 1-7").Should().BeTrue();
    }
}
