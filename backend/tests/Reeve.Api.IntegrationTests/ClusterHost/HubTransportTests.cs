using System.Net;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Reeve.Api.Hubs;

namespace Reeve.Api.IntegrationTests.ClusterHost;

[Collection("IntegrationTests")]
public sealed class HubTransportTests(ReeveApiFactory factory)
{
    [Theory]
    [InlineData(DeviceUpdatesHub.Route)]
    [InlineData(WorkflowExecutionHub.Route)]
    [InlineData(AdminUpdatesHub.Route)]
    [InlineData(WorkflowDebugHub.Route)]
    [InlineData(WorkloadLogStreamHub.Route)]
    public async Task Negotiating_with_a_hub_offers_WebSockets_only(string route)
    {
        await factory.ResetDatabaseAsync();
        using var client = factory.CreateClient();

        using var response = await client.PostAsync($"{route}/negotiate?negotiateVersion=1", content: null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var negotiated = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        negotiated.RootElement.GetProperty("availableTransports").EnumerateArray()
            .Select(transport => transport.GetProperty("transport").GetString())
            .Should().Equal("WebSockets");
    }

    [Theory]
    [InlineData(HttpTransportType.LongPolling)]
    [InlineData(HttpTransportType.ServerSentEvents)]
    public async Task A_client_that_can_only_long_poll_or_stream_server_sent_events_cannot_connect(HttpTransportType transport)
    {
        await factory.ResetDatabaseAsync();
        await using var refused = new HubConnectionBuilder()
            .WithUrl("http://localhost" + DeviceUpdatesHub.Route, options =>
            {
                options.HttpMessageHandlerFactory = _ => factory.Server.CreateHandler();
                options.Transports = transport;
            })
            .Build();
        await using var control = new HubConnectionBuilder()
            .WithUrl("http://localhost" + DeviceUpdatesHub.Route, options => options.UseTestServer(factory.Server))
            .Build();

        await control.StartAsync();
        var start = () => refused.StartAsync();

        await start.Should().ThrowAsync<Exception>("the hub offers neither of these transports");
    }
}
