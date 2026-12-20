using System.Net;
using System.Text.Json;
using AwesomeAssertions;
using Orleans;
using Orleans.Runtime;
using Reeve.PluginHost.Cluster;
using Reeve.PluginHost.Grains.PoolCluster;
using Xunit;

namespace Reeve.PluginHost.Tests.Cluster;

public sealed class HttpMembershipTableTests
{
    [Fact]
    public async Task An_i_am_alive_carrying_only_the_silo_and_its_time_as_orleans_sends_it_reaches_the_backend_as_that_silo_and_time()
    {
        var silo = SiloAddress.New(IPAddress.Parse("10.1.2.3"), 11111, 7);
        var alive = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        var handler = new RecordingHandler();
        using var http = new HttpClient(handler);
        var table = new HttpMembershipTable(new PoolBackendClient(http, new Uri("https://backend.example"), "rpt_token", _ => { }));

        await table.UpdateIAmAlive(new MembershipEntry { SiloAddress = silo, IAmAliveTime = alive });

        handler.Path.Should().Be(PoolClusterRoutes.MembershipIAmAlive);
        var received = JsonSerializer.Deserialize(handler.Body!, PoolClusterJson.Default.IAmAliveRequest)!.ToEntry();
        (received.SiloAddress, received.IAmAliveTime).Should().Be((silo, alive));
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public string? Path { get; private set; }

        public byte[]? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Path = request.RequestUri!.AbsolutePath;
            Body = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.NoContent) { Content = new ByteArrayContent([]) };
        }
    }
}
