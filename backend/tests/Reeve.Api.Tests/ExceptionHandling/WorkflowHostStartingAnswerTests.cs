using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Api.ExceptionHandling;
using Reeve.Application.Workflows;

namespace Reeve.Api.Tests.ExceptionHandling;

public sealed class WorkflowHostStartingAnswerTests
{
    [Fact]
    public async Task A_workflow_host_that_is_starting_answers_503_with_the_named_code_and_a_retry_after_of_one_second()
    {
        var handler = new DomainExceptionHandler(NullLogger<DomainExceptionHandler>.Instance);
        var context = new DefaultHttpContext { Response = { Body = new MemoryStream() } };
        var exception = new WorkflowHostStartingException("The silo of this replica in the backend cluster is starting. Try again shortly.");

        var handled = await handler.TryHandleAsync(context, exception, CancellationToken.None);

        handled.Should().BeTrue();
        context.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        context.Response.Headers.RetryAfter.ToString().Should().Be("1");
        context.Response.ContentType.Should().StartWith("application/problem+json");
        context.Response.Body.Position = 0;
        var body = await JsonSerializer.DeserializeAsync<JsonElement>(context.Response.Body);
        body.GetProperty("errorCode").GetString().Should().Be("workflow_host_starting");
        body.GetProperty("status").GetInt32().Should().Be(StatusCodes.Status503ServiceUnavailable);
        body.GetProperty("detail").GetString().Should().Be(exception.Message);
    }

    [Fact]
    public async Task Other_service_unavailable_answers_carry_no_workflow_host_code_and_no_one_second_retry()
    {
        var handler = new DomainExceptionHandler(NullLogger<DomainExceptionHandler>.Instance);
        var context = new DefaultHttpContext { Response = { Body = new MemoryStream() } };

        await handler.TryHandleAsync(context, new Reeve.Application.Plugins.PluginPoolUnreachableException("The pool is not connected."), CancellationToken.None);

        context.Response.Headers.ContainsKey("Retry-After").Should().BeFalse();
        context.Response.Body.Position = 0;
        var body = await JsonSerializer.DeserializeAsync<JsonElement>(context.Response.Body);
        body.GetProperty("errorCode").GetString().Should().Be("plugin_pool_unreachable");
    }
}
