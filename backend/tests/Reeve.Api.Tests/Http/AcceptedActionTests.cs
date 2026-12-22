using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Time.Testing;
using Reeve.Api.Http;
using Xunit;

namespace Reeve.Api.Tests.Http;

public sealed class AcceptedActionTests
{
    private readonly FakeTimeProvider time = new();

    [Fact]
    public async Task A_request_cancelled_before_the_action_starts_is_not_accepted()
    {
        var context = new DefaultHttpContext { RequestAborted = new CancellationToken(canceled: true) };
        var started = false;

        var act = () => AcceptedAction.RunAsync(context, _ =>
        {
            started = true;
            return Task.FromResult<ActionResult>(new NoContentResult());
        }, time);

        await act.Should().ThrowAsync<OperationCanceledException>();
        started.Should().BeFalse();
    }

    [Fact]
    public async Task An_accepted_action_finishes_after_its_caller_left()
    {
        using var caller = new CancellationTokenSource();
        var context = new DefaultHttpContext { RequestAborted = caller.Token };

        var result = await AcceptedAction.RunAsync(context, async limit =>
        {
            await caller.CancelAsync();
            limit.ThrowIfCancellationRequested();
            return new NoContentResult();
        }, time);

        result.Should().BeOfType<NoContentResult>();
    }

    [Fact]
    public async Task An_action_that_runs_into_the_limit_answers_504_and_counts_as_a_device_outcome()
    {
        var context = new DefaultHttpContext();
        var run = AcceptedAction.RunAsync(context, async limit =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, limit);
            return new NoContentResult();
        }, time);

        time.Advance(AcceptedAction.Limit - TimeSpan.FromMilliseconds(1));
        run.IsCompleted.Should().BeFalse();
        time.Advance(TimeSpan.FromMilliseconds(1));
        var result = await run;

        var answer = result.Should().BeOfType<ObjectResult>().Subject;
        answer.StatusCode.Should().Be(StatusCodes.Status504GatewayTimeout);
        answer.Value.Should().BeOfType<ProblemDetails>().Which.Detail.Should().NotBeNullOrWhiteSpace();
        context.Response.StatusCode = StatusCodes.Status504GatewayTimeout;
        ApiRequestLogLevel.GetLevel(context, 0, null).Should().Be(Serilog.Events.LogEventLevel.Warning);
    }

    [Fact]
    public async Task A_cancellation_that_is_not_the_limit_stays_a_cancellation()
    {
        var act = () => AcceptedAction.RunAsync(new DefaultHttpContext(),
            _ => Task.FromException<ActionResult>(new OperationCanceledException()), time);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }
}
