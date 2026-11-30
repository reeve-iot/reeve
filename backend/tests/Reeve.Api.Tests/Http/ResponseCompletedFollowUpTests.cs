using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Api.Http;

namespace Reeve.Api.Tests.Http;

public sealed class ResponseCompletedFollowUpTests
{
    [Fact]
    public async Task Inside_a_request_the_follow_up_waits_for_the_response_to_complete()
    {
        var response = new CompletableResponse();
        var http = new DefaultHttpContext();
        http.Features.Set<IHttpResponseFeature>(response);
        var ran = 0;
        var followUps = new ResponseCompletedFollowUp(new HttpContextAccessor { HttpContext = http }, NullLogger<ResponseCompletedFollowUp>.Instance);

        await followUps.AfterAcknowledgementAsync(() => { ran++; return Task.CompletedTask; });

        ran.Should().Be(0);
        await response.CompleteAsync();
        ran.Should().Be(1);
    }

    [Fact]
    public async Task Outside_a_request_the_follow_up_runs_at_once()
    {
        var ran = 0;
        var followUps = new ResponseCompletedFollowUp(new HttpContextAccessor(), NullLogger<ResponseCompletedFollowUp>.Instance);

        await followUps.AfterAcknowledgementAsync(() => { ran++; return Task.CompletedTask; });

        ran.Should().Be(1);
    }

    [Fact]
    public async Task A_failing_follow_up_does_not_fail_the_completed_response()
    {
        var response = new CompletableResponse();
        var http = new DefaultHttpContext();
        http.Features.Set<IHttpResponseFeature>(response);
        var followUps = new ResponseCompletedFollowUp(new HttpContextAccessor { HttpContext = http }, NullLogger<ResponseCompletedFollowUp>.Instance);

        await followUps.AfterAcknowledgementAsync(() => throw new InvalidOperationException("bus down"));

        await response.Invoking(r => r.CompleteAsync()).Should().NotThrowAsync();
    }

    private sealed class CompletableResponse : HttpResponseFeature
    {
        private readonly List<(Func<object, Task> Callback, object State)> completed = [];

        public override void OnCompleted(Func<object, Task> callback, object state) => completed.Add((callback, state));

        public async Task CompleteAsync()
        {
            foreach (var (callback, state) in completed) await callback(state);
        }
    }
}
