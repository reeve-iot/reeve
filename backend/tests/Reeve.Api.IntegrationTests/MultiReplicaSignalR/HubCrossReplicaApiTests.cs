using System.Net.WebSockets;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.Hubs;
using Reeve.Api.IntegrationTests.MultiReplicaTotp;
using Reeve.Application.Devices;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests.MultiReplicaSignalR;

[Collection("IntegrationTests")]
public sealed class HubCrossReplicaApiTests : IAsyncLifetime
{
    private const string SetDeviceStreamMethod = "SetDeviceStream";

    private readonly MultiReplicaTotpTestFixture fixture = new();
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private TotpReplicaApiFactory[] replicas = null!;
    private Guid userId;

    public async ValueTask InitializeAsync()
    {
        await fixture.InitializeAsync();
        replicas = [new TotpReplicaApiFactory(fixture, sharedEncryptor: null), new TotpReplicaApiFactory(fixture, sharedEncryptor: null)];
        foreach (var replica in replicas)
        {
            _ = replica.Services;
        }

        (userId, _) = await replicas[0].SeedTestUserWithPasswordAsync(
            $"xrep-hub-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId, "XrepHubPass!123");
        TestAuthHandler.UserId = userId;
    }

    public async ValueTask DisposeAsync()
    {
        TestAuthHandler.UserId = defaultUserId;
        foreach (var replica in replicas)
        {
            try { await replica.DisposeAsync(); } catch (TaskCanceledException) { } catch (ObjectDisposedException) { }
        }

        await fixture.DisposeAsync();
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    public async Task A_socket_opened_on_one_replica_without_negotiating_receives_what_the_other_replica_publishes(
        int connectTo, int publishFrom)
    {
        await using var connection = new HubConnectionBuilder()
            .WithUrl("http://localhost" + DeviceUpdatesHub.Route, options =>
            {
                options.SkipNegotiation = true;
                options.Transports = HttpTransportType.WebSockets;
                options.WebSocketFactory = (context, cancellationToken) =>
                    ConnectAsync(replicas[connectTo], context.Uri, cancellationToken);
            })
            .Build();
        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.On<string>(DeviceUpdatesHub.DeviceStateChangedMethod, payload => received.TrySetResult(payload));

        await connection.StartAsync();
        await connection.InvokeAsync(SetDeviceStreamMethod, true);
        var hub = replicas[publishFrom].Services.GetRequiredService<IHubContext<DeviceUpdatesHub>>();
        await hub.Clients.Group(DeviceViewers.GroupName(userId))
            .SendAsync(DeviceUpdatesHub.DeviceStateChangedMethod, "published on the other replica");

        (await received.Task.WaitAsync(TimeSpan.FromSeconds(10))).Should().Be(
            "published on the other replica", "the Redis backplane carries the user's group across replicas");
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task A_negotiated_connection_opens_only_on_the_replica_that_negotiated_it(
        int transportTo, bool connects)
    {
        await using var connection = new HubConnectionBuilder()
            .WithUrl("http://localhost" + DeviceUpdatesHub.Route, options =>
            {
                options.Transports = HttpTransportType.WebSockets;
                options.HttpMessageHandlerFactory = _ => replicas[0].Server.CreateHandler();
                options.WebSocketFactory = (context, cancellationToken) =>
                    ConnectAsync(replicas[transportTo], context.Uri, cancellationToken);
            })
            .Build();

        var start = () => connection.StartAsync();

        if (connects)
        {
            await start.Should().NotThrowAsync();
        }
        else
        {
            await start.Should().ThrowAsync<Exception>("the other replica answers 404 for a connection id it never issued");
        }
    }

    private static async ValueTask<WebSocket> ConnectAsync(TotpReplicaApiFactory replica, Uri uri, CancellationToken cancellationToken) =>
        await replica.Server.CreateWebSocketClient().ConnectAsync(uri, cancellationToken);
}
