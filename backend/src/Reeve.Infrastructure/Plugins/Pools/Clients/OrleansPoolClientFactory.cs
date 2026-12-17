using System.Net;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Configuration;
using Orleans.Connections.Security;
using Orleans.Hosting;
using Orleans.Messaging;
using Reeve.Infrastructure.Plugins.Pools.ClusterStore;
using Reeve.PluginHost.Grains.PoolCluster;

namespace Reeve.Infrastructure.Plugins.Pools.Clients;

public sealed partial class OrleansPoolClientFactory(
    IPoolCertificateAuthority authority,
    IPoolMembership membership,
    ILoggerFactory loggers,
    TimeProvider clock,
    PoolClientSettings settings) : IPoolClientFactory
{
    public async Task<IPoolClient> CreateAsync(string poolId, string tokenFingerprint, CancellationToken cancellationToken)
    {
        var issued = await authority.IssueBackendClientAsync(cancellationToken).ConfigureAwait(false);
        var certificate = issued.LoadCertificate();
        var ca = issued.LoadCaCertificate();
        var client = Build(poolId, certificate, PoolCertificateValidator.ForBackendClient(poolId, tokenFingerprint, ca, clock), [certificate, ca]);
        client.Start();
        return client;
    }

    private OrleansPoolClient Build(string poolId, X509Certificate2 certificate, PoolCertificateValidator validator, IReadOnlyList<X509Certificate2> certificates)
    {
        var logger = loggers.CreateLogger<OrleansPoolClientFactory>();
        var clusterId = PoolClusterIds.ClusterIdOf(poolId);
        var view = new PoolClientView(clock);
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddSingleton<ILoggerFactory>(new WarningLoggerFactory(loggers));
        builder.Services.AddSingleton<IGatewayListProvider>(new PoolGatewayListProvider(poolId, membership, settings.ExpectedBuild, view, settings.GatewayRefresh));
        builder.UseOrleansClient(client =>
        {
            client.Configure<ClusterOptions>(options =>
            {
                options.ClusterId = clusterId;
                options.ServiceId = clusterId;
            });
            client.Configure<GatewayOptions>(options => options.GatewayListRefreshPeriod = settings.GatewayRefresh);
            client.UseConnectionRetryFilter(async (_, token) =>
            {
                await Task.Delay(settings.RetryDelay, clock, token).ConfigureAwait(false);
                return true;
            });
            client.AddGatewayCountChangedHandler((_, change) => view.SetLink(change.NumberOfConnectedGateways > 0 ? PoolLink.Connected : PoolLink.Connecting));
            client.UseTls(certificate, options =>
            {
                options.RemoteCertificateMode = RemoteCertificateMode.RequireCertificate;
                options.RemoteCertificateValidation = (remote, _, _) => Admit(validator.Validate(remote), poolId, logger);
            });
        });
        return new OrleansPoolClient(poolId, builder.Build(), view, certificates, settings.StopBudget, loggers.CreateLogger<OrleansPoolClient>());
    }

    private static bool Admit(CertificateVerdict verdict, string poolId, ILogger logger)
    {
        if (verdict is CertificateVerdict.Refused refused)
        {
            LogRefused(logger, poolId, refused.Reason.ToString(), refused.Subject ?? "none");
            return false;
        }

        return true;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The client of the pool {PoolId} refused a silo: its certificate was refused as {Reason} (subject {Subject}).")]
    private static partial void LogRefused(ILogger logger, string poolId, string reason, string subject);
}
