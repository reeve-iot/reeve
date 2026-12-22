using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Orleans;
using Orleans.Configuration;
using Orleans.Hosting;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Cluster.HostWindow;
using Reeve.Infrastructure.OrleansStore;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Pools.ClusterStore;
using System.Security.Cryptography.X509Certificates;

namespace Reeve.Infrastructure.IntegrationTests.BackendCluster;

internal sealed class BackendSiloCluster : IAsyncDisposable
{
    private const int ActiveStatus = 3;

    private readonly ReeveDbContext database;
    private readonly PoolCertificateAuthority authority;
    private readonly SiloSetup setup;
    private readonly List<ClusterSilo> silos = [];
    private int created;

    private BackendSiloCluster(ReeveDbContext database, PoolCertificateAuthority authority, string storeConnectionString, SiloSetup setup)
    {
        this.database = database;
        this.authority = authority;
        this.setup = setup;
        StoreConnectionString = storeConnectionString;
    }

    public string StoreConnectionString { get; }

    public string ConnectionString => database.Database.GetConnectionString()!;

    public IReadOnlyList<ClusterSilo> Silos => [.. silos];

    public static async Task<BackendSiloCluster> StartAsync(int siloCount, SiloSetup setup)
    {
        var database = await TestDbContextFactory.CreateAsync();
        var store = new NpgsqlConnectionStringBuilder(OrleansDatabaseOptions.InSchema(database.Database.GetConnectionString()!))
        {
            Pooling = true,
        }.ConnectionString;
        var installer = new OrleansStoreInstaller(
            Options.Create(new OrleansDatabaseOptions { ConnectionString = store }),
            new NoOtherMembers(),
            NullLogger<OrleansStoreInstaller>.Instance);
        await installer.EnsureAsync();
        var authority = new PoolCertificateAuthority(
            new PoolCaStore(ScopeFactoryForTests.Handing(database), TestDbContextFactory.DataProtectionProvider, TimeProvider.System),
            TimeProvider.System);
        var cluster = new BackendSiloCluster(database, authority, store, setup);
        for (var index = 0; index < siloCount; index++)
        {
            await cluster.AddSiloAsync();
        }

        return cluster;
    }

    public Task<ClusterSilo> AddSiloAsync() => AddSiloAsync(setup);

    public async Task<ClusterSilo> AddSiloAsync(SiloSetup siloSetup)
    {
        var name = $"backend-it-{Interlocked.Increment(ref created) - 1}";
        var issued = await authority.IssueBackendSiloAsync(CancellationToken.None);
        var certificate = issued.LoadCertificate();
        var ca = issued.LoadCaCertificate();
        var services = new ServiceCollection();
        services.AddSingleton(TimeProvider.System);
        siloSetup.Main(services, name);
        var main = services.BuildServiceProvider();
        var plan = new BackendSiloPlan(
            name,
            IPAddress.Loopback,
            FreePort(),
            StoreConnectionString,
            certificate,
            ca,
            main,
            main.GetServices<BackendSiloForward>().Select(forward => forward.ServiceType).ToList(),
            siloSetup.Loggers ?? NullLoggerFactory.Instance,
            siloSetup.GrainAssemblies,
            builder =>
            {
                Fast(builder);
                siloSetup.Extend?.Invoke(builder);
            });
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = BackendSilo.Build(plan, ended);
        using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await host.StartAsync(budget.Token);
        var silo = new ClusterSilo(name, host, main, certificate, ca, ended.Task);
        silos.Add(silo);
        return silo;
    }

    public async Task<IBackendSiloRun> LaunchAsync(IServiceProvider main, string replicaId)
    {
        var launcher = new BackendSiloLauncher(
            authority,
            Options.Create(new BackendClusterOptions { AdvertisedAddress = IPAddress.Loopback.ToString(), SiloPort = FreePort() }),
            Options.Create(new OrleansDatabaseOptions { ConnectionString = StoreConnectionString }),
            new ConfigurationBuilder().AddInMemoryCollection([KeyValuePair.Create<string, string?>(ReplicaIdResolver.WorkflowKey, replicaId)]).Build(),
            main,
            main.GetServices<BackendSiloForward>(),
            main.GetServices<BackendSiloExtension>(),
            NullLoggerFactory.Instance);
        using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        return await launcher.LaunchAsync(budget.Token);
    }

    public async Task StopGracefullyAsync(ClusterSilo silo)
    {
        silos.Remove(silo);
        using var budget = new CancellationTokenSource(BackendSilo.StopBudget);
        await silo.Host.StopAsync(budget.Token);
        silo.Dispose();
    }

    public async Task StopUngracefullyAsync(ClusterSilo silo)
    {
        silos.Remove(silo);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        try
        {
            await silo.Host.StopAsync(cancelled.Token);
        }
        catch (Exception)
        {
        }

        silo.Dispose();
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
            using var budget = new CancellationTokenSource(BackendSilo.StopBudget);
            try
            {
                await silo.Host.StopAsync(budget.Token);
            }
            catch (Exception)
            {
            }

            silo.Dispose();
        }

        NpgsqlConnection.ClearAllPools();
        await database.DisposeAsync();
    }

    private static void Fast(ISiloBuilder silo)
    {
        silo.Configure<ReminderOptions>(options => options.MinimumReminderPeriod = TimeSpan.FromSeconds(1));
        silo.Configure<ClusterMembershipOptions>(options =>
        {
            options.ProbeTimeout = TimeSpan.FromSeconds(1);
            options.NumMissedProbesLimit = 2;
            options.NumVotesForDeathDeclaration = 1;
            options.TableRefreshTimeout = TimeSpan.FromSeconds(2);
        });
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private sealed class NoOtherMembers : IHostWindowCheck
    {
        public Task DecideAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task RaiseFloorAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<bool> OtherMembersLiveAsync(CancellationToken cancellationToken) => Task.FromResult(false);
    }
}

internal sealed record SiloSetup(
    Action<IServiceCollection, string> Main,
    IReadOnlyCollection<Assembly> GrainAssemblies,
    Action<ISiloBuilder>? Extend = null,
    ILoggerFactory? Loggers = null);

internal sealed class ClusterSilo(string name, IHost host, ServiceProvider main, X509Certificate2 certificate, X509Certificate2 ca, Task ended) : IDisposable
{
    public string Name { get; } = name;

    public Task Ended { get; } = ended;

    public IServiceProvider Services => Host.Services;

    public IHost Host { get; } = host;

    public IGrainFactory Grains => Host.Services.GetRequiredService<IGrainFactory>();

    public void Dispose()
    {
        Host.Dispose();
        main.Dispose();
        certificate.Dispose();
        ca.Dispose();
    }
}
