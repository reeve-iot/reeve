using System.Threading.Channels;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Workflows.Grains;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workflows.Grains;

public sealed class WorkflowRunCallsTests : IDisposable
{
    private static readonly Guid Run = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid OtherRun = Guid.Parse("66666666-7777-8888-9999-000000000000");

    private readonly ArmedTimeProvider time = new();
    private readonly RecordingLogger<WorkflowRunCalls> logger = new();
    private readonly IWorkflowRunGrain grain = Substitute.For<IWorkflowRunGrain>();
    private readonly List<string> attempts = [];
    private readonly WorkflowRunCalls calls;

    public WorkflowRunCallsTests() => calls = TestRunCalls.Create(time, logger);

    public void Dispose() => calls.Dispose();

    [Fact]
    public void The_first_attempt_is_made_before_the_send_returns()
    {
        calls.Send(grain, Run, Named("a"));
        calls.Send(grain, Run, Named("b"));

        attempts.Should().Equal("a", "b");
    }

    [Fact]
    public async Task A_call_that_fails_is_repeated_after_the_interval_and_no_earlier_until_it_is_taken()
    {
        var delivery = new WorkflowRunDelivery("k", 3, null, null);
        var taken = Channel.CreateUnbounded<WorkflowRunDelivery>();
        var failures = 2;
        grain.Deliver(Arg.Any<WorkflowRunDelivery>()).Returns(call =>
        {
            taken.Writer.TryWrite(call.Arg<WorkflowRunDelivery>());
            return failures-- > 0 ? Task.FromException(new InvalidOperationException("no activation")) : Task.CompletedTask;
        });

        calls.Deliver(grain, Run, delivery);

        (await NextAsync(taken)).Should().BeSameAs(delivery);
        await time.ArmedAsync();
        time.Advance(TestRunCalls.Interval - TimeSpan.FromMilliseconds(1));
        taken.Reader.TryRead(out _).Should().BeFalse();
        time.Advance(TimeSpan.FromMilliseconds(1));
        (await NextAsync(taken)).Should().BeSameAs(delivery);
        await time.ArmedAsync();
        time.Advance(TestRunCalls.Interval);
        (await NextAsync(taken)).Should().BeSameAs(delivery);
        time.Advance(TestRunCalls.Interval * 3);
        taken.Reader.TryRead(out _).Should().BeFalse();
        logger.Warnings.Should().HaveCount(2);
    }

    [Fact]
    public async Task The_calls_behind_a_failing_one_keep_their_order_and_another_run_is_not_held_up()
    {
        var last = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failing = true;
        calls.Send(grain, Run, _ =>
        {
            attempts.Add("head");
            if (failing)
            {
                failing = false;
                return Task.FromException(new InvalidOperationException("no activation"));
            }

            return Task.CompletedTask;
        });
        calls.Send(grain, Run, Named("second"));
        calls.Send(grain, Run, _ =>
        {
            attempts.Add("third");
            last.TrySetResult();
            return Task.CompletedTask;
        });
        calls.Send(grain, OtherRun, Named("other"));

        attempts.Should().Equal("head", "other");
        await time.ArmedAsync();
        time.Advance(TestRunCalls.Interval);
        await last.Task.WaitAsync(TimeSpan.FromSeconds(10));
        attempts.Should().Equal("head", "other", "head", "second", "third");
    }

    [Fact]
    public async Task A_delivery_past_the_cap_replaces_the_oldest_one_still_waiting_and_never_a_send()
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivered = new List<long>();
        grain.Deliver(Arg.Any<WorkflowRunDelivery>()).Returns(call =>
        {
            delivered.Add(call.Arg<WorkflowRunDelivery>().WaitSequence);
            return held.Task;
        });
        calls.Deliver(grain, Run, new WorkflowRunDelivery("k", 0, null, null));
        calls.Send(grain, Run, _ =>
        {
            delivered.Add(-1);
            return Task.CompletedTask;
        });
        for (var sequence = 1; sequence < WorkflowRunCalls.DeliveryCap - 1; sequence++)
        {
            calls.Deliver(grain, Run, new WorkflowRunDelivery("k", sequence, null, null));
        }

        logger.Warnings.Should().BeEmpty();
        calls.Deliver(grain, Run, new WorkflowRunDelivery("k", 999, null, null));
        calls.Send(grain, Run, _ =>
        {
            sent.TrySetResult();
            return Task.CompletedTask;
        });

        logger.Warnings.Should().ContainSingle().Which.Should().Contain("delivery k at wait 1 ").And.Contain(Run.ToString());
        held.SetResult();
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(10));
        delivered.Should().Equal([0, -1, .. Enumerable.Range(2, WorkflowRunCalls.DeliveryCap - 3).Select(sequence => (long)sequence), 999]);
    }

    [Fact]
    public async Task A_repeated_call_does_not_carry_the_context_of_the_caller_that_opened_the_lane()
    {
        var caller = new AsyncLocal<string?> { Value = "request" };
        var repeated = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failing = true;
        calls.Send(grain, Run, _ =>
        {
            if (failing)
            {
                failing = false;
                return Task.FromException(new InvalidOperationException("no activation"));
            }

            repeated.TrySetResult(caller.Value);
            return Task.CompletedTask;
        });
        caller.Value = null;

        await time.ArmedAsync();
        time.Advance(TestRunCalls.Interval);

        (await repeated.Task.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeNull();
    }

    [Fact]
    public async Task A_disposed_replica_stops_repeating_and_says_how_many_calls_of_each_run_are_lost()
    {
        calls.Send(grain, Run, _ =>
        {
            attempts.Add("head");
            return Task.FromException(new InvalidOperationException("no activation"));
        });
        calls.Send(grain, Run, Named("second"));
        await time.ArmedAsync();
        var before = logger.Warnings.Count;

        calls.Dispose();
        time.Advance(TestRunCalls.Interval * 2);
        calls.Send(grain, OtherRun, Named("late"));

        attempts.Should().Equal("head");
        logger.Warnings.Skip(before).Should().SatisfyRespectively(
            warning => warning.Should().Contain("2 call(s)").And.Contain(Run.ToString()),
            warning => warning.Should().Contain("1 call(s)").And.Contain(OtherRun.ToString()));
    }

    private static Task<WorkflowRunDelivery> NextAsync(Channel<WorkflowRunDelivery> channel) =>
        channel.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

    private Func<IWorkflowRunGrain, Task> Named(string name) => _ =>
    {
        attempts.Add(name);
        return Task.CompletedTask;
    };
}
