using AwesomeAssertions;

namespace Reeve.Infrastructure.IntegrationTests.Frontend;

public sealed class FrontendProxyTests(FrontendProxyFixture proxy) : IClassFixture<FrontendProxyFixture>
{
    public static readonly TheoryData<string> ProxiedPaths =
    [
        "api/auth/login",
        "hubs/updates",
        "api/devices/3f0c/camera/stream.ws",
    ];

    [Theory]
    [MemberData(nameof(ProxiedPaths))]
    public async Task The_backend_learns_the_scheme_an_outer_proxy_was_reached_over(string path)
    {
        (await SchemeSeenByTheBackendAsync(path, "https")).Should().Be("https");
    }

    [Theory]
    [MemberData(nameof(ProxiedPaths))]
    public async Task Without_an_outer_proxy_the_backend_sees_plain_http(string path)
    {
        (await SchemeSeenByTheBackendAsync(path, outerProxyScheme: null)).Should().Be("http");
    }

    [Theory]
    [MemberData(nameof(ProxiedPaths))]
    public async Task The_backend_learns_that_an_outer_proxy_took_a_secure_web_socket(string path)
    {
        (await SchemeSeenByTheBackendAsync(path, "wss")).Should().Be("wss");
    }

    private async Task<string> SchemeSeenByTheBackendAsync(string path, string? outerProxyScheme)
    {
        using var client = new HttpClient { BaseAddress = proxy.Address };
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (outerProxyScheme is not null)
        {
            request.Headers.Add("X-Forwarded-Proto", outerProxyScheme);
        }

        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync();
    }
}
