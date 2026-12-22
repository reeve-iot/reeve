using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Api.ExceptionHandling;
using Reeve.Application.Generations;

namespace Reeve.Api.Tests.ExceptionHandling;

public sealed class ConfigurationNotLoadedAnswerTests
{
    [Fact]
    public async Task A_configuration_that_never_loaded_answers_503_and_says_which()
    {
        var handler = new DomainExceptionHandler(NullLogger<DomainExceptionHandler>.Instance);
        var context = new DefaultHttpContext { Response = { Body = new MemoryStream() } };

        await handler.TryHandleAsync(context, new ConfigurationNotLoadedException(nameof(ConfigGroup.Access)), CancellationToken.None);

        context.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        context.Response.Body.Position = 0;
        var body = await JsonSerializer.DeserializeAsync<JsonElement>(context.Response.Body);
        body.GetProperty("detail").GetString().Should().Contain("Access");
    }
}
