using System.Net;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class NativeOidcApiClientTests
{
    [Fact]
    public async Task ExchangeNativeOidcAsync_posts_the_handoff_and_verifier_to_the_native_exchange_endpoint()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, JsonSerializer.Serialize(
            new LoginClientResponse(false, false, null, TestData.DefaultUser, null),
            new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var sut = new AuthApiClient(new HttpClient(handler));

        var response = await sut.ExchangeNativeOidcAsync(
            "https://home.example.com",
            new OidcNativeExchangeRequest("handoff-token", "verifier-value"));

        response.User.Should().NotBeNull();
        handler.LastRequestUri.Should().Be("https://home.example.com/api/auth/oidc/native-exchange");
        handler.LastMethod.Should().Be(HttpMethod.Post);
        handler.LastBody.Should().Contain("\"handoff\":\"handoff-token\"")
            .And.Contain("\"bindingVerifier\":\"verifier-value\"",
                "the backend binds the hand-off to the S256 of this verifier, so both must reach it " +
                "under the camelCase names the web-defaults serializer produces");
    }

    [Fact]
    public async Task ExchangeNativeOidcAsync_surfaces_a_rejected_handoff_as_an_ApiException_with_its_status()
    {
        var handler = new RecordingHandler(
            HttpStatusCode.Unauthorized,
            """{"title":"Unauthorized","detail":"The sign-in hand-off is invalid, expired, or has already been used.","status":401}""",
            "application/problem+json");
        var sut = new AuthApiClient(new HttpClient(handler));

        var act = async () => await sut.ExchangeNativeOidcAsync(
            "https://home.example.com",
            new OidcNativeExchangeRequest("stale-token", "verifier-value"));

        var thrown = await act.Should().ThrowAsync<ApiException>();
        thrown.Which.StatusCode.Should().Be(401,
            "the view model distinguishes a dead hand-off from a network failure by status, and a " +
            "dead hand-off must send the user back to a usable login screen rather than retry");
        thrown.Which.Message.Should().Contain("hand-off");
    }

    private sealed class RecordingHandler(HttpStatusCode statusCode, string body, string mediaType = "application/json")
        : HttpMessageHandler
    {
        public string? LastRequestUri { get; private set; }
        public HttpMethod? LastMethod { get; private set; }
        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequestUri = request.RequestUri?.ToString();
            LastMethod = request.Method;
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);

            return new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(body, Encoding.UTF8, mediaType),
            };
        }
    }
}
