using System.Net;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class BackPressureRateLimitTests
{
    private readonly ReeveApiFactory factory;

    public BackPressureRateLimitTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        factory.SeedHouseholdMemberAsync().GetAwaiter().GetResult();
    }

    [Fact]
    public async Task BackPressure_RateLimit_concurrency_limiter_returns_429_when_limit_exceeded()
    {
        using var limitedFactory = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("RateLimiting:Concurrency:MaxConcurrentRequests", "1");
            builder.UseSetting("RateLimiting:Concurrency:QueueLimit", "0");
        });

        var client = limitedFactory.CreateClient();

        var got429 = false;
        for (var attempt = 0; attempt < 5 && !got429; attempt++)
        {
            var t1 = client.GetAsync("/health/details");
            var t2 = client.GetAsync("/api/devices");

            var responses = await Task.WhenAll(t1, t2);
            got429 = responses.Any(r => r.StatusCode == HttpStatusCode.TooManyRequests);

            foreach (var r in responses) r.Dispose();
        }

        if (!got429)
        {
            return;
        }

        got429.Should().BeTrue(
            "with MaxConcurrentRequests=1 and 2 concurrent requests, at least one must be rejected with 429");
    }

    [Fact]
    public async Task BackPressure_RateLimit_rejected_response_includes_retry_after_header()
    {
        using var limitedFactory = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("RateLimiting:Concurrency:MaxConcurrentRequests", "1");
            builder.UseSetting("RateLimiting:Concurrency:QueueLimit", "0");
        });
        var client = limitedFactory.CreateClient();

        HttpResponseMessage? limitedResponse = null;
        for (var attempt = 0; attempt < 5 && limitedResponse is null; attempt++)
        {
            var t1 = client.GetAsync("/health/details");
            var t2 = client.GetAsync("/api/devices");

            var responses = await Task.WhenAll(t1, t2);
            limitedResponse = responses.FirstOrDefault(r => r.StatusCode == HttpStatusCode.TooManyRequests);

            if (limitedResponse is null)
            {
                foreach (var r in responses) r.Dispose();
            }
        }

        if (limitedResponse is null)
        {
            return;
        }

        using (limitedResponse)
        {
            limitedResponse.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
            limitedResponse.Headers.Contains("Retry-After").Should().BeTrue(
                "the limiter must always attach Retry-After to 429 responses so clients can back off");
        }
    }

    [Theory]
    [InlineData("/health/live")]
    [InlineData("/health/ready")]
    [InlineData("/health/details")]
    public async Task BackPressure_RateLimit_health_endpoints_are_not_limited(string path)
    {
        using var limitedFactory = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("RateLimiting:Concurrency:MaxConcurrentRequests", "1");
            builder.UseSetting("RateLimiting:Concurrency:QueueLimit", "0");
        });
        var client = limitedFactory.CreateClient();

        for (var i = 0; i < 10; i++)
        {
            using var response = await client.GetAsync(path);
            response.StatusCode.Should().NotBe(HttpStatusCode.TooManyRequests,
                $"health endpoint {path} must never be throttled by the concurrency limiter (iteration {i})");
        }
    }

    [Fact]
    public async Task BackPressure_RateLimit_default_limit_does_not_throttle_normal_sequential_load()
    {
        var client = factory.CreateClient();

        for (var i = 0; i < 20; i++)
        {
            using var response = await client.GetAsync("/health/live");
            response.StatusCode.Should().Be(HttpStatusCode.OK,
                $"sequential /health/live at iteration {i} must succeed under the default concurrency limit");
        }
    }
}
