using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Reeve.Api.Telemetry;

namespace Reeve.Api.Tests.Telemetry;

public sealed class PrometheusScrapeGuardTests
{
    private static HttpResponse ResponseWith(int statusCode, string? contentType)
    {
        var context = new DefaultHttpContext();
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = contentType;
        return context.Response;
    }

    [Fact]
    public void Untyped_empty_200_is_an_empty_scrape()
    {
        PrometheusScrapeGuard.IsEmptyScrape(ResponseWith(StatusCodes.Status200OK, contentType: null))
            .Should().BeTrue(
                "a 200 the exporter never set a content type on is the shape a failed export leaves behind");
    }

    [Fact]
    public void A_serialised_scrape_is_left_alone()
    {
        PrometheusScrapeGuard.IsEmptyScrape(ResponseWith(StatusCodes.Status200OK, "text/plain; charset=utf-8; version=0.0.4"))
            .Should().BeFalse("the exporter typed the response, so it wrote a payload");
    }

    [Theory]
    [InlineData(StatusCodes.Status401Unauthorized)]
    [InlineData(StatusCodes.Status404NotFound)]
    [InlineData(StatusCodes.Status503ServiceUnavailable)]
    public void A_non_200_is_left_alone(int statusCode)
    {
        PrometheusScrapeGuard.IsEmptyScrape(ResponseWith(statusCode, contentType: null))
            .Should().BeFalse("only a 200 can be the lie this guard exists to catch");
    }

    [Fact]
    public void A_response_that_already_started_is_left_alone()
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpResponseFeature>(new StartedResponseFeature());

        PrometheusScrapeGuard.IsEmptyScrape(context.Response)
            .Should().BeFalse("the status line is already on the wire and must not be rewritten");
    }

    private sealed class StartedResponseFeature : Microsoft.AspNetCore.Http.Features.IHttpResponseFeature
    {
        public int StatusCode { get; set; } = StatusCodes.Status200OK;

        public string? ReasonPhrase { get; set; }

        public Microsoft.AspNetCore.Http.IHeaderDictionary Headers { get; set; } = new HeaderDictionary();

        public Stream Body { get; set; } = Stream.Null;

        public bool HasStarted => true;

        public void OnStarting(Func<object, Task> callback, object state)
        {
        }

        public void OnCompleted(Func<object, Task> callback, object state)
        {
        }
    }
}
