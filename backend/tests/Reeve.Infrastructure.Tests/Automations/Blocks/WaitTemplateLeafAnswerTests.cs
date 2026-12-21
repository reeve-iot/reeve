#pragma warning disable RWMACHINE001
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Automations.Blocks;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations.Blocks;

public sealed class WaitTemplateLeafAnswerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 10, 30, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider time = new(Now);

    private static WorkflowBlockContext Context() => new()
    {
        ExecutionId = Guid.NewGuid(),
        UserId = Guid.NewGuid(),
        Logger = NullLogger.Instance,
        Services = new FakeServices(),
    };

    private static Dictionary<string, object?> Inputs(object? pollOverride = null)
    {
        var inputs = new Dictionary<string, object?> { ["TimeoutSeconds"] = 60L };
        if (pollOverride is not null)
            inputs["PollIntervalSecondsOverride"] = pollOverride;
        return inputs;
    }

    private async Task<WorkflowWaitRecheck> AnswerAsync(Dictionary<string, object?> inputs)
    {
        var answer = await new WaitTemplateBlock(time).ExecuteOrWaitAsync(inputs, Context(), CancellationToken.None);

        return answer.Should().BeOfType<WorkflowLeafAnswer.WaitAnswer>().Which.Request
            .Should().BeOfType<WorkflowWaitRecheck>().Subject;
    }

    [Fact]
    public async Task The_answer_is_a_recheck_wait_on_the_expression_input_with_the_hosts_interval_and_no_keys()
    {
        var wait = await AnswerAsync(Inputs());

        wait.Interval.Should().BeNull();
        wait.Check.Should().Be(new WorkflowWaitCheck("Expression"));
        wait.Keys.Should().BeNull();
        wait.HostJson.Should().BeNull();
    }

    [Fact]
    public async Task The_answer_times_out_after_exactly_the_timeout_seconds()
    {
        var wait = await AnswerAsync(Inputs());

        wait.Timeout.Should().Be(TimeSpan.FromSeconds(60));
    }

    [Fact]
    public async Task A_poll_interval_override_is_validated_and_not_carried_into_the_answer()
    {
        var wait = await AnswerAsync(Inputs(pollOverride: 30L));

        wait.Interval.Should().BeNull();
    }

    [Fact]
    public async Task A_poll_interval_override_below_five_is_refused_on_the_machine_path_as_on_the_one_x_path()
    {
        var act = () => new WaitTemplateBlock(time).ExecuteOrWaitAsync(Inputs(pollOverride: 4L), Context(), CancellationToken.None);

        (await act.Should().ThrowAsync<ArgumentException>()).WithMessage("'PollIntervalSecondsOverride' must be >= 5.");
    }

    [Fact]
    public async Task A_missing_timeout_is_refused_on_the_machine_path()
    {
        var act = () => new WaitTemplateBlock(time).ExecuteOrWaitAsync(new Dictionary<string, object?>(), Context(), CancellationToken.None);

        (await act.Should().ThrowAsync<ArgumentException>()).WithMessage("'TimeoutSeconds' is required.");
    }

    [Fact]
    public async Task Each_path_reads_the_clock_once_and_agrees_on_the_instant_the_wait_times_out()
    {
        time.AutoAdvanceAmount = TimeSpan.FromSeconds(1);
        var wait = await AnswerAsync(Inputs());
        var parked = await Assert.ThrowsAsync<WorkflowSuspendException>(
            () => new WaitTemplateBlock(time).ExecuteAsync(Inputs(), Context(), CancellationToken.None));

        wait.Timeout.Should().Be(TimeSpan.FromSeconds(60));
        parked.SuspendResult.TimeoutAtUtc.Should().Be(Now.AddSeconds(1 + 60));
    }

    [Fact]
    public async Task The_timeout_follows_the_provider_the_block_was_built_with()
    {
        var block = new WaitTemplateBlock(time);
        time.Advance(TimeSpan.FromHours(3));

        var parked = await Assert.ThrowsAsync<WorkflowSuspendException>(
            () => block.ExecuteAsync(Inputs(), Context(), CancellationToken.None));

        parked.SuspendResult.TimeoutAtUtc.Should().Be(Now.AddHours(3).AddSeconds(60));
    }

    private sealed class FakeServices : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }
}
