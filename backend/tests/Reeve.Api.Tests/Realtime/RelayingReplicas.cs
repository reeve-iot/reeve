using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Reeve.Api.Realtime;
using Reeve.Api.Registration;
using Reeve.Application.Abstractions;
using Reeve.Contracts.Serialization;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Tests.Shared;

namespace Reeve.Api.Tests.Realtime;

internal sealed class RelayingReplicas : IAsyncDisposable
{
    private readonly List<RelayingReplica> started = [];
    private readonly List<RelayClient> clients = [];

    public RelayingReplicas()
    {
        Requests = new LinkedRequests(this);
    }

    public LinkedBuses Buses { get; } = new();

    public LinkedRequests Requests { get; }

    public async Task<(RelayingReplica A, RelayingReplica B)> StartTwoAsync()
    {
        var a = await StartAsync("a");
        var b = await StartAsync("b");
        Link(a, b);
        return (a, b);
    }

    public static void Link(params RelayingReplica[] linked)
    {
        foreach (var replica in linked)
        {
            replica.Replicas.Active =
                [replica.Replicas.Self, .. linked.Where(other => other != replica).Select(other => other.Replicas.Self)];
        }
    }

    public async Task<RelayingReplica> StartAsync(string replicaId)
    {
        var replicas = new FakeBackendReplicas(replicaId);
        var clock = new SignalingClock();
        var logs = new CapturedLogs();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logs);
        builder.Services.AddSignalR();
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddSingleton<IUserIdProvider, UserIdFromQuery>();
        builder.Services.AddSingleton<IBackendReplicas>(replicas);
        builder.Services.AddSingleton(Buses.Join(replicaId));
        builder.Services.AddSingleton<IReplicaRequests>(Requests);
        builder.Services.AddReeveHubRelay();
        var app = builder.Build();
        var closed = Channel.CreateUnbounded<bool>();
        app.Use(async (context, next) =>
        {
            await next(context);
            if (context.Request.Headers.Upgrade.Count > 0)
            {
                closed.Writer.TryWrite(true);
            }
        });
        app.MapHub<RoomHub>("/room");
        app.MapHub<OtherHub>("/other");
        await app.StartAsync();
        var replica = new RelayingReplica(app, replicas, clock, logs, closed.Reader);
        started.Add(replica);
        return replica;
    }

    public RelayingReplica Find(string replicaId) => started.Single(replica => replica.Replicas.Self.ReplicaId == replicaId);

    public RelayClient Client(RelayingReplica replica, string user)
    {
        var connection = new HubConnectionBuilder().WithUrl($"{replica.App.Urls.Single()}/room?user={user}").Build();
        var client = new RelayClient(connection);
        clients.Add(client);
        return client;
    }

    public async Task<RelayClient> ConnectAsync(RelayingReplica replica, string user, string room)
    {
        var client = Client(replica, user);
        await client.Connection.StartAsync();
        await client.Connection.InvokeAsync(nameof(RoomHub.Enter), room);
        return client;
    }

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
}

internal sealed record RelayingReplica(
    WebApplication App,
    FakeBackendReplicas Replicas,
    SignalingClock Clock,
    CapturedLogs Logs,
    ChannelReader<bool> ClosedSockets)
{
    public IHubContext<RoomHub> Hub { get; } = App.Services.GetRequiredService<IHubContext<RoomHub>>();

    public IHubContext<OtherHub> Other { get; } = App.Services.GetRequiredService<IHubContext<OtherHub>>();

    public async Task SocketClosedAsync() => await ClosedSockets.ReadAsync(TestContext.Current.CancellationToken);
}

internal sealed class RelayClient
{
    public const string End = "end";
    private static readonly string[] Methods = ["changed", "groups", "user", "users", "all"];
    private readonly Channel<string> received = Channel.CreateUnbounded<string>();

    public RelayClient(HubConnection connection)
    {
        Connection = connection;
        foreach (var method in Methods)
        {
            connection.On<JsonElement>(method, payload => received.Writer.TryWrite($"{method}:{payload.GetRawText()}"));
        }

        connection.On(End, () => received.Writer.TryComplete());
    }

    public HubConnection Connection { get; }

    public ValueTask<string> ReadAsync() => received.Reader.ReadAsync(TestContext.Current.CancellationToken);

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

internal sealed class RoomHub : Hub
{
    public Task Enter(string room) => Groups.AddToGroupAsync(Context.ConnectionId, room);

    public void Drop() => Context.Abort();
}

internal sealed class OtherHub : Hub;

internal sealed class UserIdFromQuery : IUserIdProvider
{
    public string? GetUserId(HubConnectionContext connection) => connection.GetHttpContext()?.Request.Query["user"];
}

internal sealed class SignalingClock : FakeTimeProvider
{
    private readonly ConcurrentDictionary<TimeSpan, Channel<bool>> timers = new();

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = base.CreateTimer(callback, state, dueTime, period);
        Timers(dueTime).Writer.TryWrite(true);
        return timer;
    }

    public async Task TimerStartedAsync(TimeSpan dueTime) =>
        await Timers(dueTime).Reader.ReadAsync(TestContext.Current.CancellationToken);

    private Channel<bool> Timers(TimeSpan dueTime) => timers.GetOrAdd(dueTime, _ => Channel.CreateUnbounded<bool>());
}

internal sealed class CapturedLogs : ILoggerProvider, ILogger
{
    public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();

    public ILogger CreateLogger(string categoryName) => this;

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

    public void Log<TState>(
        LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (IsEnabled(logLevel))
        {
            Entries.Enqueue((logLevel, formatter(state, exception)));
        }
    }

    public void Dispose()
    {
    }
}

internal sealed class LinkedRequests(RelayingReplicas replicas) : IReplicaRequests
{
    private readonly Channel<HubAudienceChanged> sent = Channel.CreateUnbounded<HubAudienceChanged>();
    private readonly Channel<HubAudienceChanged> heard = Channel.CreateUnbounded<HubAudienceChanged>();

    public ConcurrentQueue<(string To, HubAudienceChanged Change)> Asked { get; } = new();

    public Func<HubAudienceChanged, Task<bool>> Arrives { get; set; } = _ => Task.FromResult(true);

    public async Task<ReplicaAnswer<TAnswer>> AskAsync<TRequest, TAnswer>(
        string replicaId, TRequest request, TimeSpan timeout, CancellationToken ct)
    {
        var change = Wire<HubAudienceChanged>(request);
        Asked.Enqueue((replicaId, change));
        sent.Writer.TryWrite(change);
        if (!await Arrives(change))
        {
            return new ReplicaAnswer<TAnswer>.NoAnswer();
        }

        return new ReplicaAnswer<TAnswer>.Answered(Wire<TAnswer>(await DeliverAsync(replicaId, change)));
    }

    public async Task<HubAudienceHeard> DeliverAsync(string replicaId, HubAudienceChanged change)
    {
        await using var scope = replicas.Find(replicaId).App.Services.CreateAsyncScope();
        var answer = await scope.ServiceProvider.GetRequiredService<HubAudienceChangedHandler>()
            .HandleAsync(change, CancellationToken.None);
        heard.Writer.TryWrite(change);
        return answer;
    }

    public ValueTask<HubAudienceChanged> SentAsync() => sent.Reader.ReadAsync(TestContext.Current.CancellationToken);

    public ValueTask<HubAudienceChanged> HeardAsync() => heard.Reader.ReadAsync(TestContext.Current.CancellationToken);

    private static T Wire<T>(object? value) => JsonSerializer.Deserialize<T>(
        JsonSerializer.Serialize(value, JsonSerializerOptionsDefaults.CanonicalWire), JsonSerializerOptionsDefaults.CanonicalWire)!;
}

internal sealed class LinkedBuses
{
    private readonly ConcurrentBag<Bus> buses = [];
    private readonly ConcurrentQueue<(string To, string Json)> delivered = new();
    private int published;

    public bool Down { get; set; }

    public int Published => Volatile.Read(ref published);

    public int RelaysTo(string replicaId, string hub = nameof(RoomHub)) =>
        delivered.Count(relay => relay.To == replicaId
            && JsonDocument.Parse(relay.Json).RootElement.GetProperty("hub").GetString() == hub);

    public IClusterBus Join(string replicaId)
    {
        var bus = new Bus(this, replicaId);
        buses.Add(bus);
        return bus;
    }

    private async Task DeliverAsync<T>(Bus from, IReadOnlyCollection<string>? to, string channel, T payload)
    {
        Interlocked.Increment(ref published);
        if (Down)
        {
            throw new InvalidOperationException("The bus is down.");
        }

        var json = JsonSerializer.Serialize(payload, JsonSerializerOptionsDefaults.CanonicalWire);
        foreach (var bus in buses.Where(bus => bus != from && (to is null || to.Contains(bus.ReplicaId))))
        {
            delivered.Enqueue((bus.ReplicaId, json));
            foreach (var handler in bus.Handlers.Where(handler => handler.Channel == channel))
            {
                await handler.Deliver(json);
            }
        }
    }

    private sealed class Bus(LinkedBuses link, string replicaId) : IClusterBus
    {
        public string ReplicaId { get; } = replicaId;

        public ConcurrentBag<(string Channel, Func<string, Task> Deliver)> Handlers { get; } = [];

        public Task PublishAsync<T>(string channel, T payload, CancellationToken cancellationToken = default) =>
            link.DeliverAsync(this, null, channel, payload);

        public Task PublishToAsync<T>(
            IReadOnlyCollection<string> replicaIds, string channel, T payload, CancellationToken cancellationToken = default) =>
            link.DeliverAsync(this, replicaIds, channel, payload);

        public IDisposable Subscribe<T>(
            string channel, Func<T, CancellationToken, Task> handler, Func<CancellationToken, Task>? onReconcile = null,
            Func<CancellationToken, Task>? onMessagesLost = null)
        {
            Handlers.Add((channel, json => handler(
                JsonSerializer.Deserialize<T>(json, JsonSerializerOptionsDefaults.CanonicalWire)!, CancellationToken.None)));
            return new CancellationTokenSource();
        }
    }
}
