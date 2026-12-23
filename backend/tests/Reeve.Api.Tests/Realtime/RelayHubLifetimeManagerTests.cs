using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Api.Realtime;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Tests.Shared;

namespace Reeve.Api.Tests.Realtime;

public sealed class RelayHubLifetimeManagerTests : IAsyncLifetime
{
    private const string Kitchen = "kitchen";
    private readonly LinkedBuses buses = new();
    private readonly List<Replica> started = [];
    private readonly List<Client> clients = [];

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var client in clients)
        {
            await client.Connection.DisposeAsync();
        }

        foreach (var replica in started)
        {
            await replica.App.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_group_send_reaches_each_member_once_with_the_same_payload_on_both_replicas()
    {
        var (a, b) = await StartTwoAsync();
        var onA = await ConnectAsync(a, "ann", Kitchen);
        var onB = await ConnectAsync(b, "ben", Kitchen);
        var elsewhere = await ConnectAsync(b, "eve", "garage");

        await a.Hub.Clients.Group(Kitchen).SendAsync("changed", new { DeviceId = 7, Name = "Lämpchen <1>", Level = (double?)null });
        await FinishAsync(a);

        var expected = """changed:{"deviceId":7,"name":"Lämpchen <1>","level":null}""";
        (await onA.ReadUntilEndAsync()).Should().Equal(expected);
        (await onB.ReadUntilEndAsync()).Should().Equal(expected);
        (await elsewhere.ReadUntilEndAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Sends_to_groups_users_and_everyone_reach_the_clients_of_the_other_replica()
    {
        var (a, b) = await StartTwoAsync();
        var ben = await ConnectAsync(b, "ben", Kitchen);
        var eve = await ConnectAsync(b, "eve", "garage");

        await a.Hub.Clients.Groups([Kitchen, "attic"]).SendAsync("groups", 1);
        await a.Hub.Clients.User("eve").SendAsync("user", 2);
        await a.Hub.Clients.Users(["ben", "eve"]).SendAsync("users", 3);
        await a.Hub.Clients.All.SendAsync("all", 4);
        await FinishAsync(a);

        (await ben.ReadUntilEndAsync()).Should().Equal("groups:1", "users:3", "all:4");
        (await eve.ReadUntilEndAsync()).Should().Equal("user:2", "users:3", "all:4");
    }

    [Fact]
    public async Task An_excluded_connection_stays_excluded_on_the_other_replica()
    {
        var (a, b) = await StartTwoAsync();
        var excluded = await ConnectAsync(b, "ben", Kitchen);
        var included = await ConnectAsync(b, "eve", Kitchen);

        await a.Hub.Clients.GroupExcept(Kitchen, [excluded.Connection.ConnectionId!]).SendAsync("changed", 1);
        await FinishAsync(a);

        (await included.ReadUntilEndAsync()).Should().Equal("changed:1");
        (await excluded.ReadUntilEndAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_message_of_one_hub_does_not_reach_the_clients_of_another()
    {
        var (a, b) = await StartTwoAsync();
        var client = await ConnectAsync(b, "ben", Kitchen);

        await a.App.Services.GetRequiredService<IHubContext<OtherHub>>().Clients.Group(Kitchen).SendAsync("changed", 1);
        await FinishAsync(a);

        (await client.ReadUntilEndAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_single_replica_publishes_nothing()
    {
        var only = await StartAsync("only");
        var client = await ConnectAsync(only, "ann", Kitchen);

        await only.Hub.Clients.Group(Kitchen).SendAsync("changed", 1);
        await FinishAsync(only);

        (await client.ReadUntilEndAsync()).Should().Equal("changed:1");
        buses.Published.Should().Be(0);
    }

    [Fact]
    public async Task A_failed_publish_still_reaches_the_clients_of_this_replica()
    {
        var (a, _) = await StartTwoAsync();
        var client = await ConnectAsync(a, "ann", Kitchen);
        buses.Down = true;

        await a.Hub.Clients.Group(Kitchen).SendAsync("changed", 1);
        await FinishAsync(a);

        (await client.ReadUntilEndAsync()).Should().Equal("changed:1");
    }

    private static Task FinishAsync(Replica sender) => sender.Hub.Clients.All.SendAsync(Client.End);

    private async Task<(Replica A, Replica B)> StartTwoAsync()
    {
        var a = await StartAsync("a");
        var b = await StartAsync("b");
        a.Replicas.Active = [a.Replicas.Self, b.Replicas.Self];
        b.Replicas.Active = [b.Replicas.Self, a.Replicas.Self];
        return (a, b);
    }

    private async Task<Replica> StartAsync(string replicaId)
    {
        var replicas = new FakeBackendReplicas(replicaId);
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSignalR();
        builder.Services.AddSingleton(typeof(HubLifetimeManager<>), typeof(RelayHubLifetimeManager<>));
        builder.Services.AddSingleton<IUserIdProvider, UserIdFromQuery>();
        builder.Services.AddSingleton<IBackendReplicas>(replicas);
        builder.Services.AddSingleton(buses.Join());
        var app = builder.Build();
        app.MapHub<RoomHub>("/room");
        app.MapHub<OtherHub>("/other");
        await app.StartAsync();
        var replica = new Replica(app, replicas);
        started.Add(replica);
        return replica;
    }

    private async Task<Client> ConnectAsync(Replica replica, string user, string room)
    {
        var connection = new HubConnectionBuilder().WithUrl($"{replica.App.Urls.Single()}/room?user={user}").Build();
        var client = new Client(connection);
        clients.Add(client);
        await connection.StartAsync();
        await connection.InvokeAsync(nameof(RoomHub.Enter), room);
        return client;
    }

    private sealed record Replica(WebApplication App, FakeBackendReplicas Replicas)
    {
        public IHubContext<RoomHub> Hub { get; } = App.Services.GetRequiredService<IHubContext<RoomHub>>();
    }

    private sealed class Client
    {
        public const string End = "end";
        private static readonly string[] Methods = ["changed", "groups", "user", "users", "all"];
        private readonly Channel<string> received = Channel.CreateUnbounded<string>();

        public Client(HubConnection connection)
        {
            Connection = connection;
            foreach (var method in Methods)
            {
                connection.On<JsonElement>(method, payload => received.Writer.TryWrite($"{method}:{payload.GetRawText()}"));
            }

            connection.On(End, () => received.Writer.TryComplete());
        }

        public HubConnection Connection { get; }

        public async Task<List<string>> ReadUntilEndAsync()
        {
            var messages = new List<string>();
            await foreach (var message in received.Reader.ReadAllAsync(TestContext.Current.CancellationToken))
            {
                messages.Add(message);
            }

            return messages;
        }
    }

    private sealed class RoomHub : Hub
    {
        public Task Enter(string room) => Groups.AddToGroupAsync(Context.ConnectionId, room);
    }

    private sealed class OtherHub : Hub;

    private sealed class UserIdFromQuery : IUserIdProvider
    {
        public string? GetUserId(HubConnectionContext connection) => connection.GetHttpContext()?.Request.Query["user"];
    }

    private sealed class LinkedBuses
    {
        private readonly ConcurrentBag<Bus> buses = [];
        private int published;

        public bool Down { get; set; }

        public int Published => Volatile.Read(ref published);

        public IClusterBus Join()
        {
            var bus = new Bus(this);
            buses.Add(bus);
            return bus;
        }

        private async Task DeliverAsync<T>(Bus from, string channel, T payload)
        {
            Interlocked.Increment(ref published);
            if (Down)
            {
                throw new InvalidOperationException("The bus is down.");
            }

            var json = JsonSerializer.Serialize(payload, JsonSerializerOptions.Web);
            foreach (var handler in buses.Where(bus => bus != from).SelectMany(bus => bus.Handlers).Where(handler => handler.Channel == channel))
            {
                await handler.Deliver(json);
            }
        }

        private sealed class Bus(LinkedBuses link) : IClusterBus
        {
            public ConcurrentBag<(string Channel, Func<string, Task> Deliver)> Handlers { get; } = [];

            public Task PublishAsync<T>(string channel, T payload, CancellationToken cancellationToken = default) =>
                link.DeliverAsync(this, channel, payload);

            public async Task<long> PublishCountedAsync<T>(string channel, T payload, CancellationToken cancellationToken = default)
            {
                await link.DeliverAsync(this, channel, payload);
                return link.buses.Count - 1;
            }

            public IDisposable Subscribe<T>(string channel, Func<T, CancellationToken, Task> handler, Func<CancellationToken, Task>? onReconcile = null)
            {
                Handlers.Add((channel, json => handler(JsonSerializer.Deserialize<T>(json, JsonSerializerOptions.Web)!, CancellationToken.None)));
                return new CancellationTokenSource();
            }
        }
    }
}
