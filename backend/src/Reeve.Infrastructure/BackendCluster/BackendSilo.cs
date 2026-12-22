using System.Net;
using System.Reflection;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orleans;
using Orleans.Configuration;
using Orleans.Hosting;
using Orleans.Runtime;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Workflows.Grains;
using Reeve.PluginHost.Grains.PoolCluster;

namespace Reeve.Infrastructure.BackendCluster;

internal interface IBackendSiloRun : IAsyncDisposable
{
    Task Ended { get; }

    IGrainFactory Grains { get; }
}

internal sealed partial class BackendSilo : IBackendSiloRun
{
    public const string AdoNetInvariant = "Npgsql";

    public static readonly IReadOnlyCollection<Assembly> GrainAssemblies = [typeof(WorkflowGrain).Assembly];

    private static readonly Assembly OrleansRuntime = typeof(OrleansSiloGenericHostExtensions).Assembly;

    public static readonly TimeSpan StopBudget = TimeSpan.FromSeconds(30);

    private readonly IHost host;
    private readonly BackendSiloPlan plan;
    private readonly ILogger logger;

    private BackendSilo(IHost host, BackendSiloPlan plan, Task ended, ILogger logger)
    {
        this.host = host;
        this.plan = plan;
        Ended = ended;
        this.logger = logger;
    }

    public Task Ended { get; }

    public IGrainFactory Grains => host.Services.GetRequiredService<IGrainFactory>();

    public static async Task<BackendSilo> StartAsync(BackendSiloPlan plan, CancellationToken cancellationToken)
    {
        var logger = plan.Loggers.CreateLogger<BackendSilo>();
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IHost? host = null;
        try
        {
            host = Build(plan, ended);
            await host.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await StopQuietlyAsync(host, plan, logger).ConfigureAwait(false);
            throw;
        }

        LogActive(logger, plan.SiloName, plan.Address.ToString(), plan.SiloPort);
        return new BackendSilo(host, plan, ended.Task, logger);
    }

    internal static IHost Build(BackendSiloPlan plan, TaskCompletionSource ended)
    {
        var loggers = new OrleansLoggerFactory(plan.Loggers, LogLevel.Warning);
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddSingleton<ILoggerFactory>(loggers);
        builder.Services.AddSingleton<IHostLifetime, BackendSiloHostLifetime>();
        BackendSiloBridge.Apply(builder.Services, plan.Main, plan.Forwarded);
        builder.UseOrleans(silo => Configure(silo, plan, ended, loggers));
        return builder.Build();
    }

    public ValueTask DisposeAsync() => new(StopQuietlyAsync(host, plan, logger));

    private static void Configure(ISiloBuilder silo, BackendSiloPlan plan, TaskCompletionSource ended, ILoggerFactory loggers)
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
#pragma warning disable ORLEANSEXP003
        silo.AddDistributedGrainDirectory();
#pragma warning restore ORLEANSEXP003
        BackendSiloTls.Configure(
            silo,
            plan.Certificate,
            PoolCertificateValidator.ForBackendSilo(plan.Ca),
            loggers.CreateLogger(typeof(BackendSiloTls).FullName!));
        silo.Services.Replace(ServiceDescriptor.Singleton<IFatalErrorHandler>(
            new BackendSiloFatalErrorHandler(ended, loggers.CreateLogger<BackendSiloFatalErrorHandler>())));
        silo.Services.AddSingleton<ILifecycleParticipant<ISiloLifecycle>>(new EndSignal(ended));
        silo.Services.PostConfigure<GrainTypeOptions>(options => options.Classes.RemoveWhere(type => !Admitted(type, plan.GrainAssemblies)));
        plan.Extend?.Invoke(silo);
    }

    private static bool Admitted(Type grainClass, IReadOnlyCollection<Assembly> grainAssemblies) =>
        grainAssemblies.Contains(grainClass.Assembly)
        || grainClass.Assembly == OrleansRuntime;

    private static async Task StopQuietlyAsync(IHost? host, BackendSiloPlan plan, ILogger logger)
    {
        try
        {
            using var budget = new CancellationTokenSource(StopBudget);
            if (host is not null)
            {
                await host.StopAsync(budget.Token).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            LogStopFailed(logger, exception.Message);
        }
        finally
        {
            host?.Dispose();
            plan.Certificate.Dispose();
            plan.Ca.Dispose();
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The Orleans silo {SiloName} of the backend cluster is active and advertises {Address} with the silo port {SiloPort}.")]
    private static partial void LogActive(ILogger logger, string siloName, string address, int siloPort);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The Orleans silo of the backend cluster did not stop cleanly: {Reason}")]
    private static partial void LogStopFailed(ILogger logger, string reason);

    private sealed class EndSignal(TaskCompletionSource ended) : ILifecycleParticipant<ISiloLifecycle>
    {
        public void Participate(ISiloLifecycle lifecycle) =>
            lifecycle.Subscribe(
                nameof(BackendSilo),
                ServiceLifecycleStage.First,
                _ => Task.CompletedTask,
                _ =>
                {
                    ended.TrySetResult();
                    return Task.CompletedTask;
                });
    }
}
