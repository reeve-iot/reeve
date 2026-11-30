using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Application.Abstractions;
using Reeve.Application.Telemetry;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Cluster;
using Reeve.Workloads.Abstractions;
using StackExchange.Redis;

namespace Reeve.Infrastructure.IntegrationTests.Workloads;

[Collection("InfrastructureIntegration")]
public sealed class WorkloadCrossReplicaRoutingTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 7, 5, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Instance = Guid.NewGuid();

    private readonly RedisContainerFixture _redisFixture = new();
    private IConnectionMultiplexer _redis = null!;
    private ReeveDbContext _seedContext = null!;
    private string _dbName = null!;

    private RedisWorkloadPresenceStore _presence = null!;
    private WorkloadSessionClusterListener _listenerA = null!;
    private WorkloadSessionClusterListener _listenerB = null!;
    private RedisWorkloadSessionRegistry _replicaA = null!;
    private RedisWorkloadSessionRegistry _replicaB = null!;

    public async ValueTask InitializeAsync()
    {
        await _redisFixture.InitializeAsync();
        _redis = await _redisFixture.ConnectAsync();

        _dbName = $"wl_xrep_{Guid.NewGuid():N}";
        _seedContext = await TestDbContextFactory.CreateAsync(_dbName);

        _presence = new RedisWorkloadPresenceStore(new Lazy<IConnectionMultiplexer>(() => _redis), NullLogger<RedisWorkloadPresenceStore>.Instance);

        _replicaA = BuildRegistry("replica-A", out _listenerA);
        _replicaB = BuildRegistry("replica-B", out _listenerB);
        await _listenerA.StartAsync(CancellationToken.None);
        await _listenerB.StartAsync(CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        await _listenerA.StopAsync(CancellationToken.None);
        await _listenerB.StopAsync(CancellationToken.None);
        await _seedContext.DisposeAsync();
        _redis.Dispose();
        await _redisFixture.DisposeAsync();
    }

    private RedisWorkloadSessionRegistry BuildRegistry(string replicaId, out WorkloadSessionClusterListener listener)
    {
        var replica = Substitute.For<IReplicaIdentity>();
        replica.ReplicaId.Returns(replicaId);

        var redisBus = new RedisClusterBus(_redis, replica, new DomainMetrics(new NoOpMeterFactory()), NullLogger<RedisClusterBus>.Instance);
        var bus = new Reeve.Infrastructure.Workloads.WorkloadClusterBus(new Lazy<IClusterBus>(() => redisBus));
        var notifier = new WorkloadPresenceNotifier(bus, NullLogger<WorkloadPresenceNotifier>.Instance);

        var services = new ServiceCollection();
        services.AddScoped<ReeveDbContext>(_ => TestDbContextFactory.Create(_dbName, ensureFresh: false, ensureCreated: false));
        services.AddSingleton<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(TestDbContextFactory.DataProtectionProvider);
        services.AddSingleton(typeof(Microsoft.Extensions.Logging.ILogger<>), typeof(NullLogger<>));
        services.AddScoped<IWorkloadCommandStore, EfWorkloadCommandStore>();
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        var registry = new RedisWorkloadSessionRegistry(
            _presence,
            replica,
            bus,
            notifier,
            scopeFactory,
            new StubClock(Now),
            new InProcessWorkloadCommandAwaiter(),
            Options.Create(new WorkloadGatewayOptions { CommandTimeoutSeconds = 10, CommandPollIntervalMilliseconds = 100 }),
            NullLogger<RedisWorkloadSessionRegistry>.Instance);

        listener = new WorkloadSessionClusterListener(registry, bus, NullLogger<WorkloadSessionClusterListener>.Instance);
        return registry;
    }

    [Fact]
    public async Task Command_to_a_session_owned_by_another_replica_routes_via_row_plus_nudge_and_completes()
    {
        var socketB = new RecordingHandle(Instance);
        await _replicaB.RegisterAsync(socketB);

        var command = new AdapterCommand("turnOn", Guid.NewGuid());
        var sendTask = _replicaA.SendCommandAsync(Instance, command).AsTask();

        await WaitUntil(() => socketB.LastCommand is not null);
        socketB.LastCommand!.CommandKind.Should().Be("turnOn");

        await _replicaB.CompleteCommandFromResponseAsync(
            Instance,
            new AdapterCommandResponse(command.CorrelationId, Success: true, PayloadJson: "{}"),
            CancellationToken.None);

        (await sendTask).Should().Be(WorkloadCommandDispatch.Delivered);
    }

    [Fact]
    public async Task Terminate_from_a_replica_that_does_not_own_the_socket_force_closes_it_on_the_owner()
    {
        var socketB = new RecordingHandle(Instance);
        await _replicaB.RegisterAsync(socketB);

        await _replicaA.TerminateAsync(Instance, "token revoked");

        var closeReason = await socketB.Closed.WaitAsync(TimeSpan.FromSeconds(30));
        closeReason.Should().Be("token revoked");
        (await _replicaA.IsOnlineAsync(Instance)).Should().BeFalse();
    }

    private static async Task WaitUntil(Func<bool> condition, int timeoutMs = 5000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs)
            {
                throw new TimeoutException("Condition not met in time.");
            }

            await Task.Delay(25);
        }
    }

    private sealed class StubClock(DateTimeOffset now) : ISystemClock, IWorkloadClock
    {
        public DateTimeOffset UtcNow => now;
    }

    private sealed class NoOpMeterFactory : System.Diagnostics.Metrics.IMeterFactory
    {
        public System.Diagnostics.Metrics.Meter Create(System.Diagnostics.Metrics.MeterOptions options) => new(options);
        public void Dispose() { }
    }

    private sealed class RecordingHandle : IWorkloadSessionHandle
    {
        public CancellationToken ClosingToken => CancellationToken.None;

        public RecordingHandle(Guid instanceId)
        {
            InstanceId = instanceId;
            SessionId = Guid.NewGuid();
            Info = new WorkloadSessionInfo(
                instanceId, SessionId, "spec-hash", new ProtocolRange("1", "1"), "1.0.0", null, Now, Now);
        }

        public Guid InstanceId { get; }
        public Guid SessionId { get; }
        public WorkloadSessionInfo Info { get; }

        public AdapterCommand? LastCommand { get; private set; }
        private readonly TaskCompletionSource<string> _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<string> Closed => _closed.Task;

        public ValueTask<bool> SendCommandAsync(AdapterCommand command, CancellationToken cancellationToken = default)
        {
            LastCommand = command;
            return ValueTask.FromResult(true);
        }

        public ValueTask<bool> SendAsync(SessionEnvelope envelope, CancellationToken cancellationToken = default)
        {
            if (envelope.Type == SessionFrameType.Command
                && SessionProtocol.TryReadPayload<AdapterCommand>(envelope) is { IsSuccess: true, Payload: { } command })
            {
                LastCommand = command;
            }

            return ValueTask.FromResult(true);
        }

        public ValueTask CloseAsync(string reason, CancellationToken cancellationToken = default)
        {
            _closed.TrySetResult(reason);
            return ValueTask.CompletedTask;
        }
    }
}
