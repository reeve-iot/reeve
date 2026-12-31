using System.Collections.Concurrent;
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
using Orleans.Runtime;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BackendCluster;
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

    private DeviceGrainCluster()
    {
        var services = new ServiceCollection();
        services.AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(database, root));
        main = services.BuildServiceProvider();
    }

    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 5, 4, 10, 0, 0, TimeSpan.Zero));

    public GrainLogs Logs { get; } = new();

    public UnreachableStateStore FirstStore { get; } = new();

    public UnreachableStateStore SecondStore { get; } = new();

    public SiloAddress First => AddressOf(silos[0]);

    public SiloAddress Second => AddressOf(silos[1]);

    public static async Task<DeviceGrainCluster> StartAsync()
    {
        var cluster = new DeviceGrainCluster();
        var (firstSiloPort, firstGatewayPort) = (FreePort(), FreePort());
        await cluster.AddSiloAsync(cluster.FirstStore, firstSiloPort, firstGatewayPort, null);
        await cluster.AddSiloAsync(cluster.SecondStore, FreePort(), FreePort(), new IPEndPoint(IPAddress.Loopback, firstSiloPort));
        await cluster.BothKnownAsync();
        return cluster;
    }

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

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private async Task AddSiloAsync(UnreachableStateStore store, int siloPort, int gatewayPort, IPEndPoint? primary)
    {
        var written = new ServiceCollection();
        written.AddDbContext<ReeveDbContext>(options => options
            .UseNpgsql("Host=127.0.0.1;Port=1;Database=none;Username=none")
            .AddInterceptors(store));
        var writtenServices = written.BuildServiceProvider();

        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddSingleton<ILoggerFactory>(Logs);
        builder.Services.AddSingleton<IApplicationScopes>(new ApplicationScopes(main.GetRequiredService<IServiceScopeFactory>()));
        builder.Services.AddSingleton<IApplicationClock>(new ApplicationClock(Time));
        builder.Services.AddSingleton(Substitute.For<IMachineRunStore>());
        builder.Services.AddSingleton(_ => new DeviceStateWriter(
            writtenServices.GetRequiredService<IServiceScopeFactory>(), Time, NullLogger<DeviceStateWriter>.Instance));
        builder.UseOrleans(orleans => orleans.UseLocalhostClustering(siloPort, gatewayPort, primary, Cluster, Cluster));
        var silo = builder.Build();
        await silo.StartAsync();
        silos.Add(silo);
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
