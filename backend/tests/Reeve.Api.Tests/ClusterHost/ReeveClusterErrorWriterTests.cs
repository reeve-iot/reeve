using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Reeve.Api.ClusterHost;
using Reeve.Cluster.AspNetCore;

namespace Reeve.Api.Tests.ClusterHost;

public sealed class ReeveClusterErrorWriterTests
{
    [Theory]
    [InlineData(StatusCodes.Status503ServiceUnavailable, "replica_not_serving")]
    [InlineData(StatusCodes.Status503ServiceUnavailable, "replica_fenced")]
    [InlineData(StatusCodes.Status503ServiceUnavailable, "replica_behind")]
    [InlineData(StatusCodes.Status503ServiceUnavailable, "write_refused")]
    [InlineData(StatusCodes.Status202Accepted, "write_unconfirmed")]
    public async Task Writes_the_cluster_error_in_Reeve_ProblemDetails_shape(int status, string code)
    {
        var context = NewContext();
        context.Response.StatusCode = status;
        context.TraceIdentifier = "trace";

        await ReeveClusterErrorWriter.WriteAsync(context, new ClusterHttpError(status, code, "A useful detail."));

        context.Response.Body.Position = 0;
        using var document = await JsonDocument.ParseAsync(context.Response.Body);
        var body = document.RootElement;
        body.GetProperty("status").GetInt32().Should().Be(status);
        body.GetProperty("title").GetString().Should().NotBeNullOrWhiteSpace();
        body.GetProperty("detail").GetString().Should().Be("A useful detail.");
        body.GetProperty("traceId").GetString().Should().Be("trace");
        body.GetProperty("errorCode").GetString().Should().Be(code);
        context.Response.ContentType.Should().Be("application/problem+json");
    }

    private static DefaultHttpContext NewContext()
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        return context;
    }
}
