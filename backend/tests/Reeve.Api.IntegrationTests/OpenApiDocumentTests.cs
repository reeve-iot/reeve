using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Swashbuckle.AspNetCore.Swagger;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class OpenApiDocumentTests(ReeveApiFactory factory)
{
    [Fact]
    public async Task The_v1_document_generates_for_every_published_route()
    {
        var provider = factory.Services.GetRequiredService<IAsyncSwaggerProvider>();

        var document = await provider.GetSwaggerAsync("reeve");

        document.Paths.Should().NotBeEmpty(
            "a document with no paths would satisfy every other assertion here while describing nothing");
    }

    [Fact]
    public async Task Both_the_controller_routes_and_the_mounted_workflow_group_reach_the_document()
    {
        var provider = factory.Services.GetRequiredService<IAsyncSwaggerProvider>();

        var document = await provider.GetSwaggerAsync("reeve");

        document.Paths.Should().ContainKey(
            "/api/workflows/executions/{id}",
            "the admin execution-state controller is an ordinary MVC route");
        document.Paths.Should().ContainKey(
            "/api/workflows/{id}/executions/{executionId}",
            "the workflow library's endpoints are mounted as a route group and are just as public");
    }
}
