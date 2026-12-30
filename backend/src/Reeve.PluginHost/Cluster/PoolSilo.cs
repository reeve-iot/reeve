using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Configuration;
using Orleans.Hosting;
using Orleans.Runtime;
using Orleans.Providers;
using Orleans.Runtime.Hosting;
using Orleans.Runtime.MembershipService.SiloMetadata;
using Orleans.Storage;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Files;
using Reeve.PluginHost.Grains.PoolCluster;
using Reeve.PluginHost.NativePlugins;
using Reeve.PluginHost.Protocol;

namespace Reeve.PluginHost.Cluster;

internal sealed record PoolSiloPlan(PoolIdentity Identity, PoolBackendClient Backend, PoolSiloEndpointSettings Endpoints, PoolAdvertisementChoice.Advertised Advertisement, string Build, PoolFileDirectory FilesDirectory, NativePluginSettings? Native = null);

internal interface IPoolSiloRun : IAsyncDisposable
{
    Task Ended { get; }
}

internal sealed partial class PoolSilo : IPoolSiloRun
{
    public static readonly TimeSpan StopMargin = TimeSpan.FromSeconds(2);

    public static readonly TimeSpan StopBudget = PoolDeadlines.ExitBound - PoolDeadlines.ShutdownTeardown - StopMargin;

    private readonly IHost host;
    private readonly PoolIdentity identity;
    private readonly ILogger logger;

    private PoolSilo(IHost host, PoolIdentity identity, Task ended, ILogger logger)
    {
        this.host = host;
        this.identity = identity;
        Ended = ended;
        this.logger = logger;
    }

    public Task Ended { get; }

    public static async Task<IPoolSiloRun> LaunchAsync(PoolSiloEndpointSettings endpoints, PoolAdvertisementChoice.Advertised advertisement, PoolBackendClient backend, PoolFileDirectory filesDirectory, NativePluginSettings native, ILoggerFactory loggerFactory, CancellationToken cancellationToken)
    {
        var identity = await PoolCertificateFetch.FetchAsync(backend, cancellationToken).ConfigureAwait(false);
        return await StartAsync(new PoolSiloPlan(identity, backend, endpoints, advertisement, PoolBuild.Current, filesDirectory, native), loggerFactory, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<PoolSilo> StartAsync(PoolSiloPlan plan, ILoggerFactory loggerFactory, CancellationToken cancellationToken)
    {
        var logger = loggerFactory.CreateLogger<PoolSilo>();
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = Build(plan, loggerFactory, ended);
        try
        {
            await host.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await StopQuietlyAsync(host, plan.Identity, logger).ConfigureAwait(false);
            throw;
        }

        LogActive(logger, plan.Identity.PoolId, plan.Advertisement.Address.ToString(), plan.Advertisement.SiloPort, plan.Advertisement.GatewayPort);
        return new PoolSilo(host, plan.Identity, ended.Task, logger);
    }

    internal static IHost Build(PoolSiloPlan plan, ILoggerFactory loggerFactory, TaskCompletionSource ended)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddSingleton(loggerFactory);
        builder.Services.AddSingleton<IHostLifetime, PoolSiloHostLifetime>();
        builder.UseOrleans(silo => Configure(silo, plan, ended, loggerFactory));
        return builder.Build();
    }

    public ValueTask DisposeAsync() => new(StopQuietlyAsync(host, identity, logger));

    private static void Configure(ISiloBuilder silo, PoolSiloPlan plan, TaskCompletionSource ended, ILoggerFactory loggerFactory)
    {
        var clusterId = PoolClusterIds.ClusterIdOf(plan.Identity.PoolId);
        var advertisement = plan.Advertisement;
        var listenOn = advertisement.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any;
        silo.Configure<ClusterOptions>(options =>
        {
            options.ClusterId = clusterId;
            options.ServiceId = clusterId;
        });
        silo.Configure<SiloOptions>(options => options.SiloName = PoolSiloName.Of(plan.Build));
        silo.Configure<EndpointOptions>(options =>
        {
            options.AdvertisedIPAddress = advertisement.Address;
            options.SiloPort = advertisement.SiloPort;
            options.GatewayPort = advertisement.GatewayPort;
            options.SiloListeningEndpoint = new IPEndPoint(listenOn, plan.Endpoints.SiloPort);
            options.GatewayListeningEndpoint = new IPEndPoint(listenOn, plan.Endpoints.GatewayPort);
        });
        silo.Configure<ClusterMembershipOptions>(options => SiloMembership.Apply(options, SiloMembershipTimings.PoolTablePeriod));
        silo.UseSiloMetadata(new Dictionary<string, string> { [PoolSiloMetadata.BuildKey] = plan.Build });
        silo.Services.AddSingleton<IMembershipTable>(new HttpMembershipTable(plan.Backend));
        silo.Services.AddGrainStorage(ProviderConstants.DEFAULT_STORAGE_PROVIDER_NAME, (services, _) => new HttpGrainStorage(
            plan.Backend,
            services.GetRequiredService<IGrainStorageSerializer>(),
            services.GetRequiredService<Orleans.Serialization.Serializers.IActivatorProvider>()));
        PoolSiloTls.Configure(silo, plan.Identity, loggerFactory.CreateLogger(typeof(PoolSiloTls).FullName!));
        silo.AddPoolEnvelope(services => PoolEnvelopeRuntime.ForPool(
            new RegistryHostObservers(services.GetRequiredService<IGrainFactory>(), plan.Identity.PoolId),
            plan.FilesDirectory,
            TimeProvider.System,
            loggerFactory,
            new GrainInstanceCalls(services.GetRequiredService<IGrainFactory>(), TimeProvider.System),
            observations: new GrainPoolObservations(services.GetRequiredService<IGrainFactory>(), plan.Identity.PoolId, TimeProvider.System),
            process: services.GetRequiredService<ILocalSiloDetails>().SiloAddress.ToParsableString(),
            native: plan.Native,
            poolId: plan.Identity.PoolId));
        silo.Services.Replace(ServiceDescriptor.Singleton<IFatalErrorHandler>(new PoolSiloFatalErrorHandler(ended, loggerFactory.CreateLogger<PoolSiloFatalErrorHandler>())));
        silo.Services.AddSingleton<ILifecycleParticipant<ISiloLifecycle>>(new EndSignal(ended));
    }

    private static async Task StopQuietlyAsync(IHost host, PoolIdentity identity, ILogger logger)
    {
        try
        {
            using var budget = new CancellationTokenSource(StopBudget);
            await host.StopAsync(budget.Token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogStopFailed(logger, exception.Message);
        }
        finally
        {
            host.Dispose();
            identity.Dispose();
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The Orleans silo of the pool {PoolId} is active and advertises {Address} with the silo port {SiloPort} and the gateway port {GatewayPort}.")]
    private static partial void LogActive(ILogger logger, string poolId, string address, int siloPort, int gatewayPort);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The Orleans silo of the pool did not stop cleanly: {Reason}")]
    private static partial void LogStopFailed(ILogger logger, string reason);

    private sealed class EndSignal(TaskCompletionSource ended) : ILifecycleParticipant<ISiloLifecycle>
    {
        public void Participate(ISiloLifecycle lifecycle) =>
            lifecycle.Subscribe(
                nameof(PoolSilo),
                ServiceLifecycleStage.First,
                _ => Task.CompletedTask,
                _ =>
                {
                    ended.TrySetResult();
                    return Task.CompletedTask;
                });
    }
}
