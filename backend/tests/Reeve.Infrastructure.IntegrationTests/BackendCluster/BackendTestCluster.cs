using System.Net;
using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Orleans;
using Orleans.Configuration;
using Orleans.Hosting;
using Orleans.Reminders;
using Orleans.Runtime;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.BackendCluster.Singletons;
using Reeve.Infrastructure.IntegrationTests.Startup;
using Reeve.Infrastructure.OrleansStore;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Pools.ClusterStore;
using Reeve.Infrastructure.Tests.Plugins;

namespace Reeve.Infrastructure.IntegrationTests.BackendCluster;

internal sealed class BackendTestCluster : IAsyncDisposable
{
    public const string Build = "1.0.0+test";

    private const int ActiveStatus = 3;

    private static readonly TimeSpan StartBudget = TimeSpan.FromMinutes(2);

    private readonly ReeveDbContext database;
    private readonly PoolCertificateAuthority authority;
    private readonly SiloSetup setup;
    private readonly List<ClusterSilo> silos = [];
    private int created;

    private BackendTestCluster(ReeveDbContext database, PoolCertificateAuthority authority, string storeConnectionString, SiloSetup setup)
    {
        this.database = database;
        this.authority = authority;
        this.setup = setup;
        StoreConnectionString = storeConnectionString;
    }

    public string StoreConnectionString { get; }

    public string ConnectionString => database.Database.GetConnectionString()!;

    public IPoolCertificateAuthority Authority => authority;

    public IReadOnlyList<ClusterSilo> Silos => [.. silos];

    public static Task<BackendTestCluster> StartAsync(int siloCount, Action<IServiceCollection>? services = null) =>
        StartAsync(siloCount, new SiloSetup { Services = services });

    public static async Task<BackendTestCluster> StartAsync(int siloCount, SiloSetup setup)
    {
        var database = setup.PinnedStore
            ? await TestDbContextFactory.CreatePinnedAsync()
            : await TestDbContextFactory.CreateAsync();
        var store = new NpgsqlConnectionStringBuilder(OrleansDatabaseOptions.InSchema(database.Database.GetConnectionString()!))
        {
            Pooling = true,
        }.ConnectionString;
        var installer = new OrleansStoreInstaller(
            Options.Create(new OrleansDatabaseOptions { ConnectionString = store }),
            TestLiveBackends.Over(database.Database.GetConnectionString()!),
            NullLogger<OrleansStoreInstaller>.Instance);
        await installer.EnsureAsync();
        var authority = new PoolCertificateAuthority(
            new PoolCaStore(ScopeFactoryForTests.Handing(database), TestDbContextFactory.DataProtectionProvider, TimeProvider.System),
            TimeProvider.System);
        var cluster = new BackendTestCluster(database, authority, store, setup);
        try
        {
            for (var index = 0; index < siloCount; index++)
            {
                await cluster.AddSiloAsync();
            }
        }
        catch
        {
            await cluster.DisposeAsync();
            throw;
        }

        return cluster;
    }

    public Task<ClusterSilo> AddSiloAsync() => AddSiloAsync(setup);

    public async Task<ClusterSilo> AddSiloAsync(SiloSetup siloSetup)
    {
        var name = new BackendSiloName(Build, $"replica-{Interlocked.Increment(ref created) - 1}");
        var issued = await authority.IssueBackendSiloAsync(CancellationToken.None);
        var silo = new ClusterSilo(name, siloSetup, siloSetup.StoreConnectionString ?? StoreConnectionString, issued.LoadCertificate(), issued.LoadCaCertificate());
        try
        {
            using var budget = new CancellationTokenSource(StartBudget);
            await silo.StartAsync(budget.Token);
        }
        catch
        {
            await silo.KillAsync();
            throw;
        }

        silos.Add(silo);
        await PlacesGrainsEverywhereAsync(silo);
        return silo;
    }

    public async Task<BackendSilo> LaunchAsync(IServiceProvider main)
    {
        var launcher = new BackendSiloLauncher(
            authority,
            Options.Create(new BackendClusterOptions { AdvertisedAddress = IPAddress.Loopback.ToString(), SiloPort = SiloPorts.Next() }),
            Options.Create(new OrleansDatabaseOptions { ConnectionString = StoreConnectionString }),
            main.GetRequiredService<BackendSiloName>(),
            main,
            main.GetServices<BackendSiloForward>(),
            main.GetServices<BackendSiloExtension>(),
            NullLoggerFactory.Instance);
        using var budget = new CancellationTokenSource(StartBudget);
        return await launcher.LaunchAsync(budget.Token);
    }

    public void Leave(ClusterSilo silo) => silos.Remove(silo);

    public async Task StopAsync(ClusterSilo silo)
    {
        silos.Remove(silo);
        await silo.StopAsync();
    }

    public async Task KillAsync(ClusterSilo silo)
    {
        silos.Remove(silo);
        await silo.KillAsync();
    }

    public async Task EnsureRunningAsync<TGrain>()
        where TGrain : IHomeSingletonGrain
    {
        Exception? last = null;
        try
        {
            await Spin.UntilAsync(
                async () =>
                {
                    try
                    {
                        await Silos[0].Grains.GetGrain<TGrain>(0).EnsureRunning();
                        return true;
                    }
                    catch (Exception exception)
                    {
                        last = exception;
                        return false;
                    }
                },
                StartBudget);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"{typeof(TGrain).Name} did not answer: {last?.Message}", last);
        }
    }

    public async Task<IReadOnlyList<string>> ActiveSiloNamesAsync()
    {
        await using var connection = new NpgsqlConnection(StoreConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT siloname FROM orleansmembershiptable WHERE deploymentid = 'backend' AND status = @status ORDER BY siloname", connection);
        command.Parameters.AddWithValue("status", ActiveStatus);
        var names = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    public async Task<long> StoredReminderCountAsync(string reminder)
    {
        await using var connection = new NpgsqlConnection(StoreConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM orleansreminderstable WHERE serviceid = 'backend' AND remindername = @name", connection);
        command.Parameters.AddWithValue("name", reminder);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var silo in Silos)
        {
            try
            {
                await StopAsync(silo);
            }
            catch (Exception)
            {
            }
        }

        NpgsqlConnection.ClearAllPools();
        await database.DisposeAsync();
    }

    private async Task PlacesGrainsEverywhereAsync(ClusterSilo caller)
    {
        await Spin.UntilAsync(
            () => Silos.All(observer => Silos.All(observer.CanPlaceOn)), StartBudget, "the silos did not see each other as members");
        await caller.Grains.GetGrain<IManagementGrain>(0).ForceRuntimeStatisticsCollection([.. Silos.Select(silo => silo.Address)]);
    }
}

internal sealed record SiloSetup
{
    public Action<IServiceCollection>? Services { get; init; }

    public Action<IServiceCollection, string>? ServicesOfSilo { get; init; }

    public Action<ISiloBuilder>? Silo { get; init; }

    public ILoggerFactory? Loggers { get; init; }

    public FakeTimeProvider? Clock { get; init; }

    public IReadOnlyCollection<Assembly> GrainAssemblies { get; init; } = [.. BackendSilo.GrainAssemblies, typeof(SiloSetup).Assembly];

    public bool ProductionMembership { get; init; }

    public bool DrainsBeforeStop { get; init; }

    public bool PinnedStore { get; init; }

    public string? StoreConnectionString { get; init; }
}

internal sealed class ClusterSilo : IHostedLifecycleService
{
    private readonly SiloSetup setup;
    private readonly string storeConnectionString;
    private readonly X509Certificate2 certificate;
    private readonly X509Certificate2 ca;
    private readonly RecordingFatalErrorHandler fatal = new();
    private readonly CancellationTokenSource stopped = new();
    private readonly IHost main;
    private IHost? silo;
    private bool siloStopped;
    private bool killed;

    public ClusterSilo(BackendSiloName name, SiloSetup setup, string storeConnectionString, X509Certificate2 certificate, X509Certificate2 ca)
    {
        this.setup = setup;
        this.storeConnectionString = storeConnectionString;
        this.certificate = certificate;
        this.ca = ca;
        Name = name.Format();
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddSingleton<IHostLifetime, BackendSiloHostLifetime>();
        builder.Services.AddSingleton<TimeProvider>(setup.Clock ?? TimeProvider.System);
        builder.Services.AddSingleton(name);
        builder.Services.AddBackendCluster();
        builder.Services.AddSingleton<IHostedService>(this);
        setup.Services?.Invoke(builder.Services);
        setup.ServicesOfSilo?.Invoke(builder.Services, Name);
        main = builder.Build();
    }

    public string Name { get; }

    public string? FatalError => fatal.Error;

    public IServiceProvider Services => Silo.Services;

    public IServiceProvider Main => main.Services;

    public IGrainFactory Grains => Services.GetRequiredService<IGrainFactory>();

    public BackendReplicas Replicas => Main.GetRequiredService<BackendReplicas>();

    public SiloAddress Address => Services.GetRequiredService<ILocalSiloDetails>().SiloAddress;

    public bool CanPlaceOn(ClusterSilo other) =>
        Equals(Replicas.AddressOf(other.Replicas.Self.ReplicaId), other.Address)
        && Services.GetRequiredService<ISiloStatusOracle>().GetApproximateSiloStatus(other.Address) == SiloStatus.Active
        && Services.GetRequiredService<IClusterManifestProvider>().Current.Silos.ContainsKey(other.Address);

    private IHost Silo => silo ?? throw new InvalidOperationException($"The silo {Name} has not started.");

    public Task StartAsync(CancellationToken cancellationToken) => main.StartAsync(cancellationToken);

    public async Task StopAsync()
    {
        using var budget = new CancellationTokenSource(BackendSilo.StopBudget);
        try
        {
            await main.StopAsync(budget.Token);
        }
        finally
        {
            await ReleaseAsync();
        }
    }

    public async Task KillAsync()
    {
        killed = true;
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await QuietlyAsync(StopSiloAsync(cancelled.Token));
        await QuietlyAsync(main.StopAsync(cancelled.Token));
        await ReleaseAsync();
    }

    private static async Task QuietlyAsync(Task stop)
    {
        try
        {
            await stop;
        }
        catch (Exception)
        {
        }
    }

    async Task IHostedLifecycleService.StartingAsync(CancellationToken cancellationToken)
    {
        silo = BackendSilo.Build(new BackendSiloPlan(
            Name,
            IPAddress.Loopback,
            SiloPorts.Next(),
            storeConnectionString,
            certificate,
            ca,
            Main,
            Main.GetServices<BackendSiloForward>().Select(forward => forward.ServiceType).ToList(),
            setup.Loggers ?? NullLoggerFactory.Instance,
            setup.GrainAssemblies,
            Extend));
        await silo.StartAsync(cancellationToken);
        _ = Replicas.FollowAsync(Address, Services.GetRequiredService<IClusterMembershipService>(), stopped.Token);
        Main.GetRequiredService<BackendClusterGate>().Open(Grains);
    }

    Task IHostedService.StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    Task IHostedLifecycleService.StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    Task IHostedLifecycleService.StoppingAsync(CancellationToken cancellationToken)
    {
        if (!setup.DrainsBeforeStop || silo is null)
        {
            return Task.CompletedTask;
        }

        Main.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        return BackendSilo.DrainAsync(silo.Services, cancellationToken);
    }

    Task IHostedService.StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    Task IHostedLifecycleService.StoppedAsync(CancellationToken cancellationToken) => StopSiloAsync(cancellationToken);

    private async Task StopSiloAsync(CancellationToken cancellationToken)
    {
        if (silo is null || siloStopped)
        {
            return;
        }

        siloStopped = true;
        await stopped.CancelAsync();
        await silo.StopAsync(cancellationToken);
        if (killed)
        {
            return;
        }

        foreach (var work in Main.GetServices<IAfterSiloStop>())
        {
            await work.AfterSiloStopAsync(cancellationToken);
        }
    }

    private void Extend(ISiloBuilder builder)
    {
        builder.Services.AddSingleton<IFatalErrorHandler>(fatal);
        if (!setup.ProductionMembership)
        {
            Fast(builder);
        }

        if (setup.Clock is { } clock)
        {
            builder.Services.AddKeyedSingleton<TimeProvider>(TimeProviderNames.Grains, clock);
            builder.Services.AddKeyedSingleton<TimeProvider>(ReminderTimeProviderNames.Reminders, clock);
            builder.Configure<ReminderOptions>(options => options.ReminderLoadingWindow = TimeSpan.FromDays(366));
        }

        setup.Silo?.Invoke(builder);
    }

    private static void Fast(ISiloBuilder builder)
    {
        builder.Configure<ReminderOptions>(options => options.MinimumReminderPeriod = TimeSpan.FromSeconds(1));
        builder.Configure<ClusterMembershipOptions>(options =>
        {
            options.ProbeTimeout = TimeSpan.FromSeconds(1);
            options.NumMissedProbesLimit = 2;
            options.NumVotesForDeathDeclaration = 1;
            options.TableRefreshTimeout = TimeSpan.FromSeconds(2);
        });
    }

    private async Task ReleaseAsync()
    {
        silo?.Dispose();
        await ((IAsyncDisposable)main).DisposeAsync();
        stopped.Dispose();
        certificate.Dispose();
        ca.Dispose();
    }
}

internal sealed class RecordingFatalErrorHandler : IFatalErrorHandler
{
    private volatile string? error;

    public string? Error => error;

    public bool IsUnexpected(Exception exception) => true;

    public void OnFatalException(object? sender, string? context, Exception? exception) =>
        error ??= $"{context}: {exception?.Message}";
}
