using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.Http;

namespace Reeve.Api.Tests.Http;

public sealed class SecretSafeResponseCompressionProviderTests
{
    private static readonly ServiceProvider Services = new ServiceCollection()
        .AddLogging()
        .AddReeveResponseCompression()
        .BuildServiceProvider();

    private static IResponseCompressionProvider Provider => Services.GetRequiredService<IResponseCompressionProvider>();

    private static HttpContext JsonResponse(string method, string path, Endpoint? endpoint)
    {
        var context = new DefaultHttpContext { RequestServices = Services };
        context.Request.Method = method;
        context.Request.Path = path;
        context.Request.Headers.AcceptEncoding = "br, gzip";
        context.Response.ContentType = "application/json; charset=utf-8";
        context.SetEndpoint(endpoint);
        return context;
    }

    private static Endpoint ControllerEndpoint(params object[] extraMetadata) =>
        new(_ => Task.CompletedTask, new EndpointMetadataCollection([new ControllerActionDescriptor(), .. extraMetadata]), "action");

    [Theory]
    [InlineData("GET")]
    [InlineData("HEAD")]
    public void A_controller_read_is_compressed(string method)
    {
        var context = JsonResponse(method, "/api/devices", ControllerEndpoint());

        Provider.ShouldCompressResponse(context).Should().BeTrue();
        Provider.GetCompressionProvider(context)!.EncodingName.Should().Be("br");
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    public void A_controller_write_is_not_compressed_because_writes_mint_secrets(string method)
    {
        Provider.ShouldCompressResponse(JsonResponse(method, "/api/users/me/tokens", ControllerEndpoint())).Should().BeFalse();
    }

    [Fact]
    public void A_read_marked_no_response_compression_is_not_compressed()
    {
        var context = JsonResponse("GET", "/api/admin/secret-sample", ControllerEndpoint(new NoResponseCompressionAttribute()));

        Provider.ShouldCompressResponse(context).Should().BeFalse();
    }

    [Theory]
    [InlineData("/api/auth/me")]
    [InlineData("/API/Auth/oidc/callback")]
    public void An_auth_read_is_not_compressed_even_without_the_attribute(string path)
    {
        Provider.ShouldCompressResponse(JsonResponse("GET", path, ControllerEndpoint())).Should().BeFalse();
    }

    [Fact]
    public void A_path_that_only_starts_with_the_auth_prefix_is_still_eligible()
    {
        Provider.ShouldCompressResponse(JsonResponse("GET", "/api/authors", ControllerEndpoint())).Should().BeTrue();
    }

    [Fact]
    public void A_non_controller_endpoint_is_not_compressed()
    {
        var pluginEndpoint = new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(), "plugin");

        Provider.ShouldCompressResponse(JsonResponse("GET", "/api/plugins/demo/secret", pluginEndpoint)).Should().BeFalse();
    }

    [Fact]
    public void An_unmatched_request_is_not_compressed()
    {
        Provider.ShouldCompressResponse(JsonResponse("GET", "/api/nothing-here", endpoint: null)).Should().BeFalse();
    }

    [Theory]
    [InlineData("text/html")]
    [InlineData("text/event-stream")]
    [InlineData("video/mp4")]
    public void A_non_json_body_is_not_compressed(string contentType)
    {
        var context = JsonResponse("GET", "/api/devices/1/camera/stream.mp4", ControllerEndpoint());
        context.Response.ContentType = contentType;

        Provider.ShouldCompressResponse(context).Should().BeFalse();
    }

    [Fact]
    public void A_gzip_only_client_gets_gzip()
    {
        var context = JsonResponse("GET", "/api/devices", ControllerEndpoint());
        context.Request.Headers.AcceptEncoding = "gzip";

        Provider.ShouldCompressResponse(context).Should().BeTrue();
        Provider.GetCompressionProvider(context)!.EncodingName.Should().Be("gzip");
    }

    [Fact]
    public void The_rule_holds_over_https_in_both_directions()
    {
        var eligible = JsonResponse("GET", "/api/devices", ControllerEndpoint());
        eligible.Request.Scheme = "https";
        var secret = JsonResponse("GET", "/api/admin/secret-sample", ControllerEndpoint(new NoResponseCompressionAttribute()));
        secret.Request.Scheme = "https";

        Provider.ShouldCompressResponse(eligible).Should().BeTrue();
        Provider.ShouldCompressResponse(secret).Should().BeFalse();
    }
}
