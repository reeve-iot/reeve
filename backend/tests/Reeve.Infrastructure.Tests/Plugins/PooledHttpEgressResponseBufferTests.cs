using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PooledHttpEgressResponseBufferTests
{
    private const int Cap = 1024;

    public static TheoryData<string> BufferedReads => new() { "GetStringAsync", "SendAsyncThenReadAsString" };

    [Theory]
    [MemberData(nameof(BufferedReads))]
    public async Task A_buffered_read_of_a_body_over_the_host_cap_is_refused(string read)
    {
        using var client = VendedClient(bodyBytes: Cap * 4);

        var act = () => ReadAsync(client, read);

        await act.Should().ThrowAsync<HttpRequestException>();
    }

    [Theory]
    [MemberData(nameof(BufferedReads))]
    public async Task A_buffered_read_of_a_body_within_the_host_cap_succeeds(string read)
    {
        using var client = VendedClient(bodyBytes: Cap / 2);

        var body = await ReadAsync(client, read);

        body.Length.Should().Be(Cap / 2);
    }

    private static async Task<string> ReadAsync(HttpClient client, string read)
    {
        const string url = "http://192.0.2.10/description.xml";
        if (read == "GetStringAsync")
        {
            return await client.GetStringAsync(url);
        }

        using var response = await client.SendAsync(new HttpRequestMessage(HttpMethod.Get, url));
        return await response.Content.ReadAsStringAsync();
    }

    private static HttpClient VendedClient(int bodyBytes)
    {
        var inner = new FixedBodyHandler(new string('x', bodyBytes));
        var egress = new PooledHttpEgress(
            PluginEgressScope.FromGrant(PluginHostScope.FromTokens([PluginHostScope.AnyHostToken])), "acme.dlna",
            NullLogger.Instance, Substitute.For<IHttpCallSink>(), inner, _ => inner, Cap);
        return egress.CreateHttpClient();
    }

    private sealed class FixedBodyHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(body))) });
    }
}
