using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.PluginHost.Protocol;
using Xunit;

namespace Reeve.PluginHost.Tests;

public sealed class PoolExitBoundTests
{
    [Fact]
    public void An_armed_bound_calls_the_exit_with_its_code_at_the_bound_and_not_before()
    {
        var time = new FakeTimeProvider();
        var exits = new List<int>();
        using var bound = new PoolExitBound(time, exits.Add, new StringWriter());

        bound.Arm(4);
        time.Advance(PoolDeadlines.SessionEndExit - TimeSpan.FromMilliseconds(1));

        exits.Should().BeEmpty();

        time.Advance(TimeSpan.FromMilliseconds(1));

        exits.Should().Equal(4);
    }

    [Fact]
    public void A_second_arm_changes_nothing()
    {
        var time = new FakeTimeProvider();
        var exits = new List<int>();
        using var bound = new PoolExitBound(time, exits.Add, new StringWriter());

        bound.Arm(4);
        time.Advance(TimeSpan.FromSeconds(10));
        bound.Arm(0);
        time.Advance(PoolDeadlines.SessionEndExit);

        exits.Should().Equal(4);
    }

    [Fact]
    public void The_line_is_written_before_the_exit_is_called()
    {
        var time = new FakeTimeProvider();
        var error = new StringWriter();
        var seen = new List<string>();
        using var bound = new PoolExitBound(time, _ => seen.Add(error.ToString()), error);

        bound.Arm(4);
        time.Advance(PoolDeadlines.SessionEndExit);

        seen.Should().ContainSingle().Which.Should().Be(
            $"The pool did not finish its teardown within {(int)PoolDeadlines.SessionEndExit.TotalSeconds} s after its session ended; the process ends." + Environment.NewLine);
    }

    [Fact]
    public void A_disposed_bound_never_calls_the_exit()
    {
        var time = new FakeTimeProvider();
        var exits = new List<int>();
        var bound = new PoolExitBound(time, exits.Add, new StringWriter());
        bound.Arm(4);

        bound.Dispose();
        time.Advance(PoolDeadlines.SessionEndExit * 2);

        exits.Should().BeEmpty();
    }

    [Fact]
    public void A_timer_callback_that_runs_after_the_dispose_never_calls_the_exit()
    {
        var time = new CapturingTimeProvider();
        var exits = new List<int>();
        var error = new StringWriter();
        var bound = new PoolExitBound(time, exits.Add, error);
        bound.Arm(4);

        bound.Dispose();
        time.Callback!(time.State);

        exits.Should().BeEmpty();
        error.ToString().Should().BeEmpty();
    }

    [Fact]
    public void A_bound_that_was_never_armed_never_calls_the_exit()
    {
        var time = new FakeTimeProvider();
        var exits = new List<int>();
        using var bound = new PoolExitBound(time, exits.Add, new StringWriter());

        time.Advance(PoolDeadlines.SessionEndExit * 2);

        exits.Should().BeEmpty();
    }

    private sealed class CapturingTimeProvider : TimeProvider
    {
        public TimerCallback? Callback { get; private set; }

        public object? State { get; private set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Callback = callback;
            State = state;
            return new FakeTimeProvider().CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    [Fact]
    public void A_replaced_code_is_the_one_the_armed_bound_exits_with()
    {
        var time = new FakeTimeProvider();
        var exits = new List<int>();
        using var bound = new PoolExitBound(time, exits.Add, new StringWriter());

        bound.Arm(PoolHostExitCodes.SessionLost);
        bound.Replace(PoolHostExitCodes.TokenRevoked);
        time.Advance(PoolDeadlines.SessionEndExit);

        exits.Should().Equal(PoolHostExitCodes.TokenRevoked);
    }

    [Fact]
    public void Replacing_the_code_of_a_bound_that_is_not_armed_arms_it()
    {
        var time = new FakeTimeProvider();
        var exits = new List<int>();
        using var bound = new PoolExitBound(time, exits.Add, new StringWriter());

        bound.Replace(PoolHostExitCodes.TokenRevoked);
        time.Advance(PoolDeadlines.SessionEndExit);

        exits.Should().Equal(PoolHostExitCodes.TokenRevoked);
    }
}
