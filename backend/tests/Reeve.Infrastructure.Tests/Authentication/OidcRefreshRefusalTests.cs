using System.Net;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Authentication;
using Reeve.Infrastructure.Authentication;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class OidcRefreshRefusalTests
{
    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.OK)]
    public async Task An_invalid_grant_answer_is_a_refusal_of_the_refresh_token(HttpStatusCode status)
    {
        var refresh = () => RefreshAgainst(status, """{"error":"invalid_grant","error_description":"Token reused"}""");

        await refresh.Should().ThrowAsync<OidcRefreshTokenRejectedException>();
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, """{"error":"invalid_client"}""")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "upstream down")]
    [InlineData(HttpStatusCode.BadGateway, """{"error":"invalid_grant"}""")]
    public async Task Any_other_failure_is_not_a_refusal(HttpStatusCode status, string body)
    {
        var refresh = () => RefreshAgainst(status, body);

        (await refresh.Should().ThrowAsync<Exception>()).Which.Should().NotBeOfType<OidcRefreshTokenRejectedException>();
    }

    private static async Task<OidcExchangeResult> RefreshAgainst(HttpStatusCode status, string body)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Authentication:Oidc:AllowPrivateMetadata"] = "true" })
            .Build();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var client = new OidcBackchannelClient(
            new HttpClient(new FixedAnswer(status, body)),
            cache,
            configuration,
            NullLogger<OidcBackchannelClient>.Instance,
            new OidcSigningKeyRefetchGate(TimeProvider.System));

        var request = new OidcRefreshRequest(
            "Test IdP", "https://idp.example.com/", "https://idp.example.com/.well-known/openid-configuration",
            "https://idp.example.com/token", "reeve-client", "secret", "refresh-token");
        var answer = await client.RefreshTokensAsync(request);
        return await client.ValidateRefreshAsync(request, answer);
    }

    private sealed class FixedAnswer(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }
}
