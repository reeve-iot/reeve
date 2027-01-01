using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Data.Common;
using System.Net;
using System.Net.Sockets;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Orleans;
using Orleans.Hosting;
using Orleans.Metadata;
using Orleans.Runtime;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Devices.CommandLog;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Infrastructure.Tests.Devices.Grains;

internal sealed class DeviceGrainCluster : IAsyncDisposable
{
    private const string Cluster = "device-grains";

    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(90);

    private readonly List<IHost> silos = [];
    private readonly InMemoryDatabaseRoot root = new();
    private readonly string database = Guid.NewGuid().ToString();
    private readonly ServiceProvider main;
    private readonly List<CommandLogWriter> commandLogs = [];

    private DeviceGrainCluster()
    {
        var services = new ServiceCollection();
        services.AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(database, root));
        main = services.BuildServiceProvider();
    }

    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 5, 4, 10, 0, 0, TimeSpan.Zero));

    public GrainLogs Logs { get; } = new();

    private GrainArrivals Arrivals { get; } = new();

    private GrainArrivals SecondArrivals { get; } = new();

    public RecordedWakes Wakes { get; } = new();

    public UnreachableStateStore FirstStore { get; } = new();

    public UnreachableStateStore SecondStore { get; } = new();

    public SiloAddress First => AddressOf(silos[0]);

    public SiloAddress Second => AddressOf(silos[1]);

    public CommandLogWriter FirstCommandLog => commandLogs[0];

    public void ArrivesWith(Guid deviceId, DeviceGrainState carried) =>
        Arrivals.Carry(Grain(deviceId).GetGrainId(), carried);

    public DeviceGrainState CarriedToSecond(Guid deviceId) => SecondArrivals.CarriedTo(Grain(deviceId).GetGrainId());

    public async Task AddCommandLogAsync(DeviceCommandLog row) =>
        await new StoredCommandLogStore(main.GetRequiredService<IServiceScopeFactory>())
            .StoreAsync([row], CancellationToken.None);

    public static async Task<DeviceGrainCluster> StartAsync()
    {
        var cluster = new DeviceGrainCluster();
        var first = FreePortPair();
        await cluster.AddSiloAsync(cluster.FirstStore, cluster.Arrivals, first, null);
        await cluster.AddSiloAsync(
            cluster.SecondStore, cluster.SecondArrivals, FreePortPair(), new IPEndPoint(IPAddress.Loopback, first.Silo));
        await cluster.BothKnownAsync();
        await cluster.WarmUpAsync();
        return cluster;
    }

    public Task ArrivedOnSecondAsync(Guid deviceId) =>
        SecondArrivals.Of(Grain(deviceId).GetGrainId()).WaitAsync(Guard);

    public IDeviceGrain Grain(Guid deviceId) =>
        silos[0].Services.GetRequiredService<IGrainFactory>().GetGrain<IDeviceGrain>(deviceId);

    public async Task<SiloAddress?> HostOfAsync(Guid deviceId) =>
        await silos[0].Services.GetRequiredService<IGrainFactory>().GetGrain<IManagementGrain>(0)
            .GetActivationAddress(Grain(deviceId));

    public async Task<(Guid DeviceId, Guid SourceId)> AddDeviceAsync()
    {
        await using var scope = main.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var source = new DeviceSource(Guid.NewGuid(), Guid.NewGuid().ToString("N"), "Light", null, Time.GetUtcNow());
        var device = new LogicalDevice(Guid.NewGuid(), "Light", "Hall light", null, source, Time.GetUtcNow());
        db.LogicalDevices.Add(device);
        await db.SaveChangesAsync();
        return (device.Id, source.Id);
    }

    public async Task<Guid> AddSourceAsync(Guid deviceId)
    {
        await using var scope = main.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var device = await db.LogicalDevices.Include(found => found.Sources).SingleAsync(found => found.Id == deviceId);
        var source = new DeviceSource(Guid.NewGuid(), Guid.NewGuid().ToString("N"), "Light", null, Time.GetUtcNow());
        device.AttachSource(source, Time.GetUtcNow());
        db.DeviceSources.Add(source);
        await db.SaveChangesAsync();
        return source.Id;
    }

    public async ValueTask DisposeAsync()
    {
        FirstStore.Release();
        SecondStore.Release();
        for (var index = silos.Count - 1; index >= 0; index--)
        {
            await silos[index].StopAsync();
            silos[index].Dispose();
        }

        await main.DisposeAsync();
    }

    private static SiloAddress AddressOf(IHost silo) => silo.Services.GetRequiredService<ILocalSiloDetails>().SiloAddress;

    private static (int Silo, int Gateway) FreePortPair()
    {
        using var first = new TcpListener(IPAddress.Loopback, 0);
        using var second = new TcpListener(IPAddress.Loopback, 0);
        first.Start();
        second.Start();
        return (((IPEndPoint)first.LocalEndpoint).Port, ((IPEndPoint)second.LocalEndpoint).Port);
    }

    private async Task AddSiloAsync(
        UnreachableStateStore store, GrainArrivals arrivals, (int Silo, int Gateway) ports, IPEndPoint? primary)
    {
        var written = new ServiceCollection();
        written.AddDbContext<ReeveDbContext>(options => options
            .UseNpgsql("Host=127.0.0.1;Port=1;Database=none;Username=none")
            .AddInterceptors(store));
        var writtenServices = written.BuildServiceProvider();
        BuildModel(writtenServices);

        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddSingleton<ILoggerFactory>(Logs);
        builder.Services.AddSingleton<IApplicationScopes>(new ApplicationScopes(main.GetRequiredService<IServiceScopeFactory>()));
        builder.Services.AddSingleton<IApplicationClock>(new ApplicationClock(Time));
        builder.Services.AddSingleton(new DeviceWakeLoader(Wakes.Over(
            new StoredDeviceWakes(main.GetRequiredService<IServiceScopeFactory>(), Substitute.For<IMachineRunStore>()))));
        builder.Services.AddSingleton(_ => new DeviceStateWriter(
            writtenServices.GetRequiredService<IServiceScopeFactory>(), Time, NullLogger<DeviceStateWriter>.Instance));
        var commandLog = new CommandLogWriter(
            new StoredCommandLogStore(main.GetRequiredService<IServiceScopeFactory>()), Time, NullLogger<CommandLogWriter>.Instance);
        commandLogs.Add(commandLog);
        builder.Services.AddSingleton(_ => commandLog);
        builder.Services.AddSingleton<IConfigureGrainContextProvider>(arrivals);
        builder.UseOrleans(orleans => orleans.UseLocalhostClustering(ports.Silo, ports.Gateway, primary, Cluster, Cluster));
        var silo = builder.Build();
        await silo.StartAsync();
        silos.Add(silo);
    }

    private static void BuildModel(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        _ = scope.ServiceProvider.GetRequiredService<ReeveDbContext>().Model;
    }

    private async Task WarmUpAsync()
    {
        BuildModel(main);
        foreach (var silo in silos)
        {
            var deviceId = (await AddDeviceAsync()).DeviceId;
            await silo.Services.GetRequiredService<IGrainFactory>().GetGrain<IDeviceGrain>(deviceId)
                .ReadAsync([]).WaitAsync(Guard);
            var other = silos.Single(candidate => candidate != silo);
            await other.Services.GetRequiredService<IGrainFactory>().GetGrain<IDeviceGrain>(deviceId)
                .ReadAsync([]).WaitAsync(Guard);
        }
    }

    private async Task BothKnownAsync()
    {
        using var guard = new CancellationTokenSource(Guard);
        foreach (var silo in silos)
        {
            var manifests = silo.Services.GetRequiredService<IClusterManifestProvider>();
            if (manifests.Current.Silos.Count == silos.Count)
            {
                continue;
            }

            await foreach (var manifest in manifests.Updates.WithCancellation(guard.Token))
            {
                if (manifest.Silos.Count == silos.Count)
                {
                    break;
                }
            }
        }
    }
}

internal sealed class RecordedWakes
{
    private readonly ConcurrentQueue<KeyValuePair<Guid, DeviceWakeParts>> asked = new();

    public DeviceWakeParts[] Of(Guid deviceId) =>
        [.. asked.Where(entry => entry.Key == deviceId).Select(entry => entry.Value)];

    public IDeviceWakeQuery Over(IDeviceWakeQuery inner) => new Recording(inner, asked);

    private sealed class Recording(IDeviceWakeQuery inner, ConcurrentQueue<KeyValuePair<Guid, DeviceWakeParts>> asked)
        : IDeviceWakeQuery
    {
        public Task<IReadOnlyDictionary<Guid, DeviceWake>> LoadAsync(IReadOnlyDictionary<Guid, DeviceWakeParts> devices)
        {
            foreach (var device in devices)
            {
                asked.Enqueue(device);
            }

            return inner.LoadAsync(devices);
        }
    }
}

internal sealed class StoredCommandLogStore(IServiceScopeFactory scopes) : ICommandLogStore
{
    public async Task StoreAsync(IReadOnlyList<DeviceCommandLog> rows, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        database.DeviceCommandLogs.AddRange(rows);
        await database.SaveChangesAsync(cancellationToken);
    }
}

internal sealed class GrainArrivals : IConfigureGrainContextProvider, IConfigureGrainContext
{
    private readonly ConcurrentDictionary<GrainId, TaskCompletionSource> arrivals = new();
    private readonly ConcurrentDictionary<GrainId, DeviceGrainState> carrying = new();
    private readonly ConcurrentDictionary<GrainId, DeviceGrainState> carried = new();

    public Task Of(GrainId grain) => Arrival(grain).Task;

    public void Carry(GrainId grain, DeviceGrainState state) => carrying[grain] = state;

    public DeviceGrainState CarriedTo(GrainId grain) => carried[grain];

    public bool TryGetConfigurator(GrainType grainType, GrainProperties properties, out IConfigureGrainContext configurator)
    {
        configurator = this;
        return grainType == GrainType.Create("device");
    }

    public void Configure(IGrainContext context)
    {
        context.ObservableLifecycle.AddMigrationParticipant(new Arriving(context.GrainId, carried));
        context.ObservableLifecycle.Subscribe(
            nameof(GrainArrivals), GrainLifecycleStage.Last, _ =>
            {
                Arrival(context.GrainId).TrySetResult();
                return Task.CompletedTask;
            });
        if (carrying.TryRemove(context.GrainId, out var state))
        {
            context.Rehydrate(new Carrying(state));
        }
    }

    private TaskCompletionSource Arrival(GrainId grain) =>
        arrivals.GetOrAdd(grain, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

    private sealed class Arriving(GrainId grain, ConcurrentDictionary<GrainId, DeviceGrainState> carried)
        : IGrainMigrationParticipant
    {
        public void OnDehydrate(IDehydrationContext dehydrationContext)
        {
        }

        public void OnRehydrate(IRehydrationContext rehydrationContext)
        {
            if (rehydrationContext.TryGetValue("device", out DeviceGrainState? state))
            {
                carried[grain] = state;
            }
        }
    }

    private sealed class Carrying(DeviceGrainState state) : IRehydrationContext
    {
        public IEnumerable<string> Keys => ["device"];

        public bool TryGetBytes(string key, out ReadOnlySequence<byte> value)
        {
            value = default;
            return false;
        }

        public bool TryGetValue<T>(string key, [NotNullWhen(true)] out T? value)
        {
            if (key == "device" && state is T found)
            {
                value = found;
                return true;
            }

            value = default;
            return false;
        }
    }
}

internal sealed class UnreachableStateStore : DbCommandInterceptor, IDbConnectionInterceptor
{
    public const string Fault = "the state database is away";

    private readonly ConcurrentQueue<string> statements = new();
    private TaskCompletionSource? held;
    private TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public IReadOnlyCollection<string> Statements => statements;

    public Task Reached => reached.Task;

    public void Hold()
    {
        reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public void Release()
    {
        var released = held;
        held = null;
        released?.TrySetResult();
    }

    public async ValueTask<InterceptionResult> ConnectionOpeningAsync(
        DbConnection connection, ConnectionEventData eventData, InterceptionResult result,
        CancellationToken cancellationToken = default)
    {
        if (held is { } gate)
        {
            reached.TrySetResult();
            await gate.Task.WaitAsync(cancellationToken);
        }

        return InterceptionResult.Suppress();
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        statements.Enqueue(command.CommandText);
        throw new InvalidOperationException(Fault);
    }
}

internal sealed class GrainLogs : ILoggerFactory
{
    private readonly ConcurrentQueue<Exception?> endedWithoutStore = new();

    public IReadOnlyCollection<Exception?> EndedWithoutStore => endedWithoutStore;

    public ILogger CreateLogger(string categoryName) =>
        categoryName.EndsWith(".DeviceGrain", StringComparison.Ordinal) ? new Category(endedWithoutStore) : NullLogger.Instance;

    public void AddProvider(ILoggerProvider provider)
    {
    }

    public void Dispose()
    {
    }

    private sealed class Category(ConcurrentQueue<Exception?> warnings) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                warnings.Enqueue(exception);
            }
        }
    }
}
