using System.Net;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class HealthLimiterApiTests
{
    private const string HoldHeader = "X-Test-Hold";

    private readonly ReeveApiFactory factory;

    public HealthLimiterApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    [Theory]
    [InlineData("/health/live")]
    [InlineData("/health/ready")]
    [InlineData("/health/details")]
    public async Task Health_request_without_a_credential_is_served_while_the_limiter_is_saturated(string path)
    {
        var status = await SendWhileSaturatedAsync(path, _ => { });

        status.Should().NotBe(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task Health_details_with_a_bearer_is_limited_while_the_limiter_is_saturated()
    {
        var status = await SendWhileSaturatedAsync("/health/details", request => request.Headers.Authorization = new("Bearer", "test"));

        status.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task Health_details_with_only_a_cookie_is_limited_while_the_limiter_is_saturated()
    {
        var status = await SendWhileSaturatedAsync("/health/details", request => request.Headers.Add("Cookie", "rv_session=unknown"));

        status.Should().Be(HttpStatusCode.TooManyRequests);
    }

    private async Task<HttpStatusCode> SendWhileSaturatedAsync(string path, Action<HttpRequestMessage> shape)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var limited = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("RateLimiting:Concurrency:MaxConcurrentRequests", "1");
            builder.UseSetting("RateLimiting:Concurrency:QueueLimit", "0");
            builder.ConfigureTestServices(services => services.Configure<MvcOptions>(
                options => options.Filters.Add(new HoldingResourceFilter(entered, release.Task))));
        });
        var client = limited.CreateClient();

        using var hold = new HttpRequestMessage(HttpMethod.Get, "/api/rooms");
        hold.Headers.Authorization = new("Bearer", "test");
        hold.Headers.Add(HoldHeader, "1");
        var held = client.SendAsync(hold);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(60));

            using var control = new HttpRequestMessage(HttpMethod.Get, "/api/rooms");
            control.Headers.Authorization = new("Bearer", "test");
            using var controlResponse = await client.SendAsync(control);
            controlResponse.StatusCode.Should().Be(HttpStatusCode.TooManyRequests, "the held request must own the only permit");

            using var probe = new HttpRequestMessage(HttpMethod.Get, path);
            shape(probe);
            using var response = await client.SendAsync(probe);
            return response.StatusCode;
        }
        finally
        {
            release.TrySetResult();
            using var heldResponse = await held;
        }
    }

    private sealed class HoldingResourceFilter(TaskCompletionSource entered, Task release) : IAsyncResourceFilter
    {
        public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
        {
            if (context.HttpContext.Request.Headers.ContainsKey(HoldHeader))
            {
                entered.TrySetResult();
                await release;
            }

            await next();
        }
    }
}
