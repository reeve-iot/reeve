using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Reeve.Application.Bootstrap;

namespace Reeve.Api.IntegrationTests.Recovery;

[Collection("IntegrationTests")]
public sealed class OidcCallbackSafeModeTests
{
    private readonly ReeveApiFactory factory;

    public OidcCallbackSafeModeTests(ReeveApiFactory factory)
    {
        this.factory = factory;
    }

    [Fact]
    public async Task OidcCallback_does_not_return_503_when_safe_mode_inactive()
    {
        using var clientFactory = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll(typeof(ISafeModeState));
                services.AddSingleton<ISafeModeState>(new SafeModeState(false, null));
            });
        });
        var client = clientFactory.CreateClient();

        var response = await client.GetAsync(
            "/api/auth/oidc/callback?code=test-code&state=test-state");

        response.StatusCode.Should().NotBe(HttpStatusCode.ServiceUnavailable,
            "with safe mode inactive, the callback must proceed past the safe-mode guard");
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "missing PKCE/state cookies must surface as 400, proving the safe-mode guard is the only 503 source");
    }
}
