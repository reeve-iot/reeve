using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using Xunit;
using static Reeve.PluginHost.Tests.Egress.LoopbackHttpServer;

namespace Reeve.PluginHost.Tests.Egress;

public sealed class PoolHttpEgressConnectionCloseTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_request_that_asks_to_close_its_connection_neither_takes_nor_leaves_a_pooled_one(bool pinned)
    {
        await using var http = new LoopbackHttpServer(_ => ServedResponse.Ok());
        await using var rig = new EgressRig(_ => SocksAnswer.Relay(http.EndPoint));
        using var client = rig.Egress.CreateHttpClient(pinned ? Pinned() : null);
        var url = $"http://granted.test:{http.Port}/control";

        await SendAsync(client, url, close: false);
        await SendAsync(client, url, close: true);
        await SendAsync(client, url, close: true);
        await SendAsync(client, url, close: false);

        rig.Socks.Connections.Should().HaveCount(3, "each closing request has a connection of its own and the plain ones share one");
        http.Requests.Should().HaveCount(4);
    }

    [Fact]
    public async Task A_redirect_on_the_same_host_of_a_closing_request_goes_over_a_connection_of_its_own()
    {
        await using var http = new LoopbackHttpServer(request => request.Target == "/start"
            ? ServedResponse.Redirect("/final")
            : ServedResponse.Ok("final"));
        await using var rig = new EgressRig(_ => SocksAnswer.Relay(http.EndPoint));
        using var client = rig.Egress.CreateHttpClient();
        client.DefaultRequestHeaders.ConnectionClose = true;

        var body = await Guarded.For(client.GetStringAsync($"http://granted.test:{http.Port}/start", TestContext.Current.CancellationToken), "the final response");

        body.Should().Be("final");
        rig.Socks.Connections.Should().HaveCount(2);
    }

    private static PluginHttpClientOptions Pinned() => new()
    {
        TrustedCertificates = new Dictionary<string, PluginTrustedCertificate>
        {
            ["other.test"] = new() { Sha256Thumbprints = [new string('a', 64)] },
        },
    };

    private static async Task SendAsync(HttpClient client, string url, bool close)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.ConnectionClose = close ? true : null;
        using var response = await Guarded.For(client.SendAsync(request, TestContext.Current.CancellationToken), "the response");
        response.EnsureSuccessStatusCode();
    }
}
