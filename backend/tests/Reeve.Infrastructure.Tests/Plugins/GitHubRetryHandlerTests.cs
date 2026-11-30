using System.Net;
using System.Net.Http.Headers;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class GitHubRetryHandlerTests
{
    private static readonly Uri TestUri = new("https://api.github.com/repos/example/plugin/releases");

    [Fact]
    public async Task SendAsync_returns_response_without_retry_when_first_call_is_success()
    {
        var sent = 0;
        var inner = new RecordingHandler(_ =>
        {
            sent++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[]"),
            };
        });
        var clock = new TimerCountingTimeProvider();
        var handler = new GitHubRetryHandler(NullLogger<GitHubRetryHandler>.Instance)
        {
            InnerHandler = inner,
            Time = clock,
        };

        using var invoker = new HttpMessageInvoker(handler);
        var sending = invoker.SendAsync(new HttpRequestMessage(HttpMethod.Get, TestUri), CancellationToken.None);
        sending.IsCompleted.Should().BeTrue("the inner handler answers at once, so any wait, on any clock, leaves this pending");
        using var response = await sending;

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        sent.Should().Be(1, "no retry should happen on a 200");
        clock.TimersCreated.Should().Be(0, "no delay should be incurred on a 200");
    }

    [Fact]
    public async Task SendAsync_retries_once_after_RetryAfter_seconds_then_returns_200()
    {
        const int RetryAfterSeconds = 1;
        var sent = 0;
        var inner = new RecordingHandler(_ =>
        {
            sent++;
            if (sent == 1)
            {
                var rateLimited = new HttpResponseMessage((HttpStatusCode)429);
                rateLimited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(RetryAfterSeconds));
                return rateLimited;
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[{\"name\":\"v1\"}]"),
            };
        });
        var clock = new TimerCountingTimeProvider();
        var handler = new GitHubRetryHandler(NullLogger<GitHubRetryHandler>.Instance)
        {
            MaxRetryAfter = TimeSpan.FromSeconds(5),
            InnerHandler = inner,
            Time = clock,
        };

        using var invoker = new HttpMessageInvoker(handler);
        var sending = invoker.SendAsync(new HttpRequestMessage(HttpMethod.Get, TestUri), CancellationToken.None);
        await clock.WaitForTimersAsync(1);
        clock.Advance(TimeSpan.FromSeconds(RetryAfterSeconds) - TimeSpan.FromMilliseconds(1));
        sending.IsCompleted.Should().BeFalse("the retry waits the whole Retry-After");
        Volatile.Read(ref sent).Should().Be(1);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        using var response = await sending.WaitAsync(TimeSpan.FromSeconds(30));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        sent.Should().Be(2, "the handler must retry exactly once on 429 within the cap");
        (await response.Content.ReadAsStringAsync()).Should().Be("[{\"name\":\"v1\"}]");
    }

    [Fact]
    public async Task SendAsync_does_not_retry_when_RetryAfter_exceeds_cap_and_surfaces_429()
    {
        var sent = 0;
        var inner = new RecordingHandler(_ =>
        {
            sent++;
            var rateLimited = new HttpResponseMessage((HttpStatusCode)429);
            rateLimited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(9999));
            return rateLimited;
        });
        var clock = new TimerCountingTimeProvider();
        var handler = new GitHubRetryHandler(NullLogger<GitHubRetryHandler>.Instance)
        {
            InnerHandler = inner,
            Time = clock,
        };

        using var invoker = new HttpMessageInvoker(handler);
        var sending = invoker.SendAsync(new HttpRequestMessage(HttpMethod.Get, TestUri), CancellationToken.None);
        sending.IsCompleted.Should().BeTrue("the inner handler answers at once, so any wait, on any clock, leaves this pending");
        using var response = await sending;

        response.StatusCode.Should().Be((HttpStatusCode)429);
        sent.Should().Be(1, "an over-cap Retry-After must not trigger a retry");
        clock.TimersCreated.Should().Be(0, "no delay should be incurred when the Retry-After exceeds the cap");
    }

    [Fact]
    public async Task SendAsync_does_not_retry_when_429_has_no_RetryAfter_header()
    {
        var sent = 0;
        var inner = new RecordingHandler(_ =>
        {
            sent++;
            return new HttpResponseMessage((HttpStatusCode)429);
        });
        var clock = new TimerCountingTimeProvider();
        var handler = new GitHubRetryHandler(NullLogger<GitHubRetryHandler>.Instance)
        {
            InnerHandler = inner,
            Time = clock,
        };

        using var invoker = new HttpMessageInvoker(handler);
        var sending = invoker.SendAsync(new HttpRequestMessage(HttpMethod.Get, TestUri), CancellationToken.None);
        sending.IsCompleted.Should().BeTrue("the inner handler answers at once, so any wait, on any clock, leaves this pending");
        using var response = await sending;

        response.StatusCode.Should().Be((HttpStatusCode)429);
        sent.Should().Be(1, "a 429 without Retry-After must not trigger a blind retry");
        clock.TimersCreated.Should().Be(0);
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }
}
