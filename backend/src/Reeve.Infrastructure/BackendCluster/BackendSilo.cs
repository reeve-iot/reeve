using System.Net;
using System.Reflection;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orleans;
using Orleans.Configuration;
using Orleans.Hosting;
using Orleans.Runtime;
using Orleans.Serialization;
using Reeve.Infrastructure.BackendCluster.Link;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.PluginHost.Grains.PoolCluster;

namespace Reeve.Infrastructure.BackendCluster;

internal sealed partial class BackendSilo : IAsyncDisposable
{
    public const string AdoNetInvariant = "Npgsql";

    public static readonly IReadOnlyCollection<Assembly> GrainAssemblies = [typeof(BackendSilo).Assembly];

    private static readonly Assembly OrleansRuntime = typeof(OrleansSiloGenericHostExtensions).Assembly;

    public static readonly TimeSpan StopBudget = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan StopGrace = TimeSpan.FromSeconds(3);

    private readonly IHost host;
    private readonly BackendSiloPlan plan;
    private readonly ILogger logger;

    private BackendSilo(IHost host, BackendSiloPlan plan, ILogger logger)
    {
        this.host = host;
        this.plan = plan;
        this.logger = logger;
    }

    public IGrainFactory Grains => host.Services.GetRequiredService<IGrainFactory>();

    public SiloAddress Address => host.Services.GetRequiredService<ILocalSiloDetails>().SiloAddress;

    public IClusterMembershipService Membership => host.Services.GetRequiredService<IClusterMembershipService>();

    public static async Task<BackendSilo> StartAsync(BackendSiloPlan plan, CancellationToken cancellationToken)
    {
        var logger = plan.Loggers.CreateLogger<BackendSilo>();
        IHost? host = null;
        try
        {
            host = Build(plan);
            await host.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await StopQuietlyAsync(host, plan, logger, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        LogActive(logger, plan.SiloName, plan.Address.ToString(), plan.SiloPort);
        return new BackendSilo(host, plan, logger);
    }

    public Task DrainAsync(CancellationToken cancellationToken) => DrainAsync(host.Services, cancellationToken);

    internal static Task DrainAsync(IServiceProvider silo, CancellationToken cancellationToken) =>
        Task.WhenAll(silo.GetServices<ISiloDrain>().Select(drain => drain.DrainAsync(cancellationToken)));

    internal static IHost Build(BackendSiloPlan plan)
    {
        var loggers = new OrleansLoggerFactory(plan.Loggers, LogLevel.Warning);
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddSingleton<ILoggerFactory>(loggers);
        builder.Services.AddSingleton<IHostLifetime, BackendSiloHostLifetime>();
        BackendSiloBridge.Apply(builder.Services, plan.Main, plan.Forwarded);
        builder.UseOrleans(silo => Configure(silo, plan, loggers));
        return builder.Build();
    }

    public Task StopAsync(CancellationToken cancellationToken) => StopQuietlyAsync(host, plan, logger, cancellationToken);

    public ValueTask DisposeAsync() => new(StopAsync(CancellationToken.None));

    private static void Configure(ISiloBuilder silo, BackendSiloPlan plan, ILoggerFactory loggers)
    {
        var listenOn = plan.Address.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any;
        silo.Configure<ClusterOptions>(options =>
        {
            options.ClusterId = BackendClusterIds.ClusterId;
            options.ServiceId = BackendClusterIds.ClusterId;
        });
        silo.Configure<SiloOptions>(options => options.SiloName = plan.SiloName);
        silo.Configure<EndpointOptions>(options =>
        {
            options.AdvertisedIPAddress = plan.Address;
            options.SiloPort = plan.SiloPort;
            options.GatewayPort = 0;
            options.SiloListeningEndpoint = new IPEndPoint(listenOn, plan.SiloPort);
        });
        silo.Configure<ClusterMembershipOptions>(options => SiloMembership.Apply(options, SiloMembershipTimings.TablePeriod));
        silo.Configure<ExceptionSerializationOptions>(options =>
        {
            options.SupportedNamespacePrefixes.Add(nameof(Npgsql));
            options.SupportedNamespacePrefixes.Add(nameof(ReeveWorkflow));
        });
        silo.UseAdoNetClustering(options =>
        {
            options.Invariant = AdoNetInvariant;
            options.ConnectionString = plan.ConnectionString;
        });
        silo.UseAdoNetReminderService(options =>
        {
            options.Invariant = AdoNetInvariant;
            options.ConnectionString = plan.ConnectionString;
        });
        silo.AddAdoNetGrainStorageAsDefault(options =>
        {
            options.Invariant = AdoNetInvariant;
            options.ConnectionString = plan.ConnectionString;
        });
#pragma warning disable ORLEANSEXP003
        silo.AddDistributedGrainDirectory();
#pragma warning restore ORLEANSEXP003
        silo.Services.AddSingleton<ReplicaLinkClient>();
        silo.AddGrainService<ReplicaLinkService>();
        silo.Services.AddSingleton<ILifecycleParticipant<ISiloLifecycle>>(services => SiloHeartbeatWatch.Over(services, plan.ConnectionString));
        BackendSiloTls.Configure(
            silo,
            plan.Certificate,
            PoolCertificateValidator.ForBackendSilo(plan.Ca),
            loggers.CreateLogger(typeof(BackendSiloTls).FullName!));
        silo.Services.PostConfigure<GrainTypeOptions>(options => options.Classes.RemoveWhere(type => !Admitted(type, plan.GrainAssemblies)));
        plan.Extend?.Invoke(silo);
    }

    private static bool Admitted(Type grainClass, IReadOnlyCollection<Assembly> grainAssemblies) =>
        grainAssemblies.Contains(grainClass.Assembly)
        || grainClass.Assembly == OrleansRuntime;

    private static async Task StopQuietlyAsync(IHost? host, BackendSiloPlan plan, ILogger logger, CancellationToken cancellationToken)
    {
        try
        {
            if (host is not null && !await BoundedHostStop.StopAsync(host, StopBudget, StopGrace, cancellationToken).ConfigureAwait(false))
            {
                LogStopAbandoned(logger);
                return;
            }
        }
        catch (Exception exception)
        {
            LogStopFailed(logger, exception.Message);
        }

        host?.Dispose();
        plan.Certificate.Dispose();
        plan.Ca.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The Orleans silo {SiloName} of the backend cluster is active and advertises {Address} with the silo port {SiloPort}.")]
    private static partial void LogActive(ILogger logger, string siloName, string address, int siloPort);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The Orleans silo of the backend cluster did not stop cleanly: {Reason}")]
    private static partial void LogStopFailed(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The Orleans silo of the backend cluster did not stop in time and is left behind; the other replicas declare it dead.")]
    private static partial void LogStopAbandoned(ILogger logger);
}
