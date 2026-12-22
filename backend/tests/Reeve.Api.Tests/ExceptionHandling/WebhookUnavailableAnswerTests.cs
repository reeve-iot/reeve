using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Api.ExceptionHandling;
using Reeve.Application.Automations;

namespace Reeve.Api.Tests.ExceptionHandling;

public sealed class WebhookUnavailableAnswerTests
{
    [Fact]
    public async Task A_webhook_call_that_could_not_be_handled_answers_503_with_its_message_and_a_retry_after_of_five_seconds()
    {
        var handler = new DomainExceptionHandler(NullLogger<DomainExceptionHandler>.Instance);
        var context = new DefaultHttpContext { Response = { Body = new MemoryStream() } };
        var exception = new WebhookUnavailableException(new InvalidOperationException("internal detail"));

        var handled = await handler.TryHandleAsync(context, exception, CancellationToken.None);

        handled.Should().BeTrue();
        context.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        context.Response.Headers.RetryAfter.ToString().Should().Be("5");
        context.Response.Body.Position = 0;
        var body = await JsonSerializer.DeserializeAsync<JsonElement>(context.Response.Body);
        body.GetProperty("detail").GetString().Should().Be(exception.Message);
    }
}
