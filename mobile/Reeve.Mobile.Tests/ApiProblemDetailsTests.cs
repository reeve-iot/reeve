using System.Net;
using System.Net.Http.Headers;
using System.Text;
using AwesomeAssertions;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class ApiProblemDetailsTests
{
    [Fact]
    public async Task Api_problem_parser_populates_code_and_retry_after()
    {
        using var response = Problem();
        response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(3));
        var exception = await ApiProblemDetails.CreateExceptionAsync(response, CancellationToken.None);
        exception.ErrorCode.Should().Be("database_unavailable");
        exception.RetryAfter.Should().Be(TimeSpan.FromSeconds(3));

        using var dated = Problem();
        dated.Headers.RetryAfter = new RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddSeconds(10));
        (await ApiProblemDetails.CreateExceptionAsync(dated, CancellationToken.None)).RetryAfter.Should().BeGreaterThan(TimeSpan.Zero);
    }

    private static HttpResponseMessage Problem() => new(HttpStatusCode.ServiceUnavailable)
    {
        Content = new StringContent("""{"title":"refused","errorCode":"database_unavailable"}""", Encoding.UTF8, "application/problem+json"),
    };
}
