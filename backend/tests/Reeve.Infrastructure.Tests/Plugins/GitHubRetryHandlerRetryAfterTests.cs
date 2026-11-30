using System.Net;
using System.Net.Http.Headers;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class GitHubRetryHandlerRetryAfterTests
{
    private static readonly Uri TestUri = new("https://api.github.com/repos/example/plugin/releases");

    [Fact]
    public async Task SendAsync_retries_when_RetryAfter_is_HttpDate_within_cap()
    {
        var sent = 0;
        var inner = new RecordingHandler(_ =>
        {
            sent++;
            if (sent == 1)
            {
                var rateLimited = new HttpResponseMessage((HttpStatusCode)429);
                rateLimited.Headers.RetryAfter = new RetryConditionHeaderValue(
                    DateTimeOffset.UtcNow.AddMilliseconds(50));
                return rateLimited;
            }
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var handler = new GitHubRetryHandler(NullLogger<GitHubRetryHandler>.Instance)
        {
            MaxRetryAfter = TimeSpan.FromSeconds(5),
            InnerHandler = inner,
        };

        using var invoker = new HttpMessageInvoker(handler);
        using var response = await invoker.SendAsync(
            new HttpRequestMessage(HttpMethod.Get, TestUri), CancellationToken.None);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        sent.Should().Be(2, "an HTTP-date Retry-After within the cap must trigger one retry");
    }

    [Fact]
    public async Task SendAsync_does_not_crash_when_RetryAfter_HttpDate_is_in_the_past()
    {
        var sent = 0;
        var inner = new RecordingHandler(_ =>
        {
            sent++;
            if (sent == 1)
            {
                var rateLimited = new HttpResponseMessage((HttpStatusCode)429);
                rateLimited.Headers.RetryAfter = new RetryConditionHeaderValue(
                    DateTimeOffset.UtcNow.AddSeconds(-30));
                return rateLimited;
            }
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var handler = new GitHubRetryHandler(NullLogger<GitHubRetryHandler>.Instance)
        {
            InnerHandler = inner,
        };

        using var invoker = new HttpMessageInvoker(handler);

        var act = async () =>
        {
            using var _ = await invoker.SendAsync(
                new HttpRequestMessage(HttpMethod.Get, TestUri), CancellationToken.None);
        };

        await act.Should().NotThrowAsync<ArgumentOutOfRangeException>(
            "a past Retry-After date must not crash the handler with Task.Delay's negative-span exception");
    }

    [Fact]
    public async Task SendAsync_retries_immediately_when_RetryAfter_is_zero()
    {
        var sent = 0;
        var inner = new RecordingHandler(_ =>
        {
            sent++;
            if (sent == 1)
            {
                var rateLimited = new HttpResponseMessage((HttpStatusCode)429);
                rateLimited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
                return rateLimited;
            }
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var handler = new GitHubRetryHandler(NullLogger<GitHubRetryHandler>.Instance)
        {
            InnerHandler = inner,
        };

        var start = DateTimeOffset.UtcNow;
        using var invoker = new HttpMessageInvoker(handler);
        using var response = await invoker.SendAsync(
            new HttpRequestMessage(HttpMethod.Get, TestUri), CancellationToken.None);
        var elapsed = DateTimeOffset.UtcNow - start;

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        sent.Should().Be(2, "a zero Retry-After is still within the cap; retry must occur");
        elapsed.Should().BeLessThan(TimeSpan.FromMilliseconds(500),
            "Retry-After: 0 should not introduce any measurable delay");
    }

    [Fact]
    public async Task SendAsync_surfaces_429_when_RetryAfter_is_malformed()
    {
        var sent = 0;
        var inner = new RecordingHandler(_ =>
        {
            sent++;
            var rateLimited = new HttpResponseMessage((HttpStatusCode)429);
            rateLimited.Headers.TryAddWithoutValidation("Retry-After", "not-a-number");
            return rateLimited;
        });
        var handler = new GitHubRetryHandler(NullLogger<GitHubRetryHandler>.Instance)
        {
            InnerHandler = inner,
        };

        using var invoker = new HttpMessageInvoker(handler);
        using var response = await invoker.SendAsync(
            new HttpRequestMessage(HttpMethod.Get, TestUri), CancellationToken.None);

        response.StatusCode.Should().Be((HttpStatusCode)429);
        sent.Should().Be(1, "a malformed Retry-After must not trigger a blind retry");
    }

    [Fact]
    public async Task SendAsync_propagates_cancellation_during_retry_delay()
    {
        var sent = 0;
        var inner = new RecordingHandler(_ =>
        {
            sent++;
            var rateLimited = new HttpResponseMessage((HttpStatusCode)429);
            rateLimited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(5));
            return rateLimited;
        });
        var handler = new GitHubRetryHandler(NullLogger<GitHubRetryHandler>.Instance)
        {
            MaxRetryAfter = TimeSpan.FromSeconds(10),
            InnerHandler = inner,
        };

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        using var invoker = new HttpMessageInvoker(handler);

        var act = async () =>
        {
            using var _ = await invoker.SendAsync(
                new HttpRequestMessage(HttpMethod.Get, TestUri), cts.Token);
        };

        await act.Should().ThrowAsync<OperationCanceledException>(
            "cancellation during the retry-after delay must surface, not be swallowed");
        sent.Should().Be(1, "the second send must not run after cancellation");
    }

    [Fact]
    public async Task SendAsync_does_not_retry_when_RetryAfter_is_one_second_over_default_cap()
    {
        var sent = 0;
        var inner = new RecordingHandler(_ =>
        {
            sent++;
            var rateLimited = new HttpResponseMessage((HttpStatusCode)429);
            rateLimited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(121));
            return rateLimited;
        });
        var handler = new GitHubRetryHandler(NullLogger<GitHubRetryHandler>.Instance)
        {
            InnerHandler = inner,
        };

        var start = DateTimeOffset.UtcNow;
        using var invoker = new HttpMessageInvoker(handler);
        using var response = await invoker.SendAsync(
            new HttpRequestMessage(HttpMethod.Get, TestUri), CancellationToken.None);
        var elapsed = DateTimeOffset.UtcNow - start;

        response.StatusCode.Should().Be((HttpStatusCode)429);
        sent.Should().Be(1, "121 s exceeds the documented default 2-minute cap; no retry expected");
        elapsed.Should().BeLessThan(TimeSpan.FromMilliseconds(500));
    }

    [Fact]
    public async Task SendAsync_retries_when_RetryAfter_is_exactly_at_default_cap()
    {
        var sent = 0;
        var inner = new RecordingHandler(_ =>
        {
            sent++;
            if (sent == 1)
            {
                var rateLimited = new HttpResponseMessage((HttpStatusCode)429);
                rateLimited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(2));
                return rateLimited;
            }
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var handler = new GitHubRetryHandler(NullLogger<GitHubRetryHandler>.Instance)
        {
            MaxRetryAfter = TimeSpan.FromMinutes(2),
            InnerHandler = inner,
        };

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        using var invoker = new HttpMessageInvoker(handler);

        var act = async () =>
        {
            using var _ = await invoker.SendAsync(
                new HttpRequestMessage(HttpMethod.Get, TestUri), cts.Token);
        };

        await act.Should().ThrowAsync<OperationCanceledException>(
            "delay == cap should be honoured (handler enters delay), then cancellation breaks us out");
        sent.Should().Be(1, "only the initial call should have happened before cancellation");
    }

    [Fact]
    public async Task SendAsync_respects_custom_MaxRetryAfter_below_the_default()
    {
        var sent = 0;
        var inner = new RecordingHandler(_ =>
        {
            sent++;
            var rateLimited = new HttpResponseMessage((HttpStatusCode)429);
            rateLimited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(1));
            return rateLimited;
        });
        var handler = new GitHubRetryHandler(NullLogger<GitHubRetryHandler>.Instance)
        {
            MaxRetryAfter = TimeSpan.FromMilliseconds(100),
            InnerHandler = inner,
        };

        using var invoker = new HttpMessageInvoker(handler);
        using var response = await invoker.SendAsync(
            new HttpRequestMessage(HttpMethod.Get, TestUri), CancellationToken.None);

        response.StatusCode.Should().Be((HttpStatusCode)429);
        sent.Should().Be(1, "custom MaxRetryAfter=100ms must reject a 1s Retry-After");
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    public async Task SendAsync_does_not_retry_on_5xx(HttpStatusCode status)
    {
        var sent = 0;
        var inner = new RecordingHandler(_ =>
        {
            sent++;
            var response = new HttpResponseMessage(status);
            response.Headers.TryAddWithoutValidation("Retry-After", "1");
            return response;
        });
        var handler = new GitHubRetryHandler(NullLogger<GitHubRetryHandler>.Instance)
        {
            InnerHandler = inner,
        };

        using var invoker = new HttpMessageInvoker(handler);
        using var response = await invoker.SendAsync(
            new HttpRequestMessage(HttpMethod.Get, TestUri), CancellationToken.None);

        response.StatusCode.Should().Be(status);
        sent.Should().Be(1, "the handler is 429-only by design; 5xx must surface unchanged");
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task SendAsync_does_not_retry_on_other_4xx(HttpStatusCode status)
    {
        var sent = 0;
        var inner = new RecordingHandler(_ =>
        {
            sent++;
            return new HttpResponseMessage(status);
        });
        var handler = new GitHubRetryHandler(NullLogger<GitHubRetryHandler>.Instance)
        {
            InnerHandler = inner,
        };

        using var invoker = new HttpMessageInvoker(handler);
        using var response = await invoker.SendAsync(
            new HttpRequestMessage(HttpMethod.Get, TestUri), CancellationToken.None);

        response.StatusCode.Should().Be(status);
        sent.Should().Be(1, "non-429 client errors must surface unchanged");
    }

    [Fact]
    public async Task SendAsync_does_not_delay_or_retry_on_200_with_stray_RetryAfter()
    {
        var sent = 0;
        var inner = new RecordingHandler(_ =>
        {
            sent++;
            var ok = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[]"),
            };
            ok.Headers.TryAddWithoutValidation("Retry-After", "30");
            return ok;
        });
        var handler = new GitHubRetryHandler(NullLogger<GitHubRetryHandler>.Instance)
        {
            InnerHandler = inner,
        };

        var start = DateTimeOffset.UtcNow;
        using var invoker = new HttpMessageInvoker(handler);
        using var response = await invoker.SendAsync(
            new HttpRequestMessage(HttpMethod.Get, TestUri), CancellationToken.None);
        var elapsed = DateTimeOffset.UtcNow - start;

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        sent.Should().Be(1, "only 429 triggers retry logic — a 200 with Retry-After must pass through");
        elapsed.Should().BeLessThan(TimeSpan.FromMilliseconds(500),
            "no delay should be incurred on a 200 regardless of Retry-After");
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }
}
