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
using Reeve.PluginHost.Protocol;

namespace Reeve.Infrastructure.Plugins.Pools.Clients;

public sealed class OrleansPoolClientFactory(
    IPoolCertificateAuthority authority,
    PoolMembershipCopies membership,
    ILoggerFactory loggers,
    TimeProvider clock,
    PoolClientSettings settings,
    IPoolMembershipWatch watch) : IPoolClientFactory
{
    public async Task<IPoolClient> CreateAsync(string poolId, string tokenFingerprint, CancellationToken cancellationToken)
    {
        var issued = await authority.IssueBackendClientAsync(cancellationToken).ConfigureAwait(false);
        var certificate = issued.LoadCertificate();
        var ca = issued.LoadCaCertificate();
        var client = Build(poolId, certificate, ca, PoolCertificateValidator.ForBackendClient(poolId, tokenFingerprint, ca, clock), [certificate, ca]);
        client.Start();
        return client;
    }

    private OrleansPoolClient Build(string poolId, X509Certificate2 certificate, X509Certificate2 ca, PoolCertificateValidator validator, IReadOnlyList<X509Certificate2> certificates)
    {
        var clusterId = PoolClusterIds.ClusterIdOf(poolId);
        var view = new PoolClientView(poolId, clock, loggers.CreateLogger<PoolClientView>());
        var link = new PoolClientLink(view);
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddSingleton<ILoggerFactory>(new OrleansLoggerFactory(loggers));
        builder.Services.AddSingleton<IGatewayListProvider>(new PoolGatewayListProvider(poolId, membership, settings.ExpectedBuild, view, watch, settings.GatewayRefresh));
        builder.UseOrleansClient(client =>
        {
            client.Configure<ClusterOptions>(options =>
            {
                options.ClusterId = clusterId;
                options.ServiceId = clusterId;
            });
            client.Configure<ClientMessagingOptions>(options =>
            {
                options.WaitForCancellationAcknowledgement = true;
                options.ResponseTimeout = settings.ResponseTimeout;
                options.MaxMessageBodySize = PoolPayloadLimits.MaxEnvelopeMessageBytes;
            });
            client.Configure<GatewayOptions>(options => options.GatewayListRefreshPeriod = settings.GatewayRefresh);
            client.Configure<TypeManagementOptions>(options => options.TypeMapRefreshInterval = settings.GatewayRefresh);
            var attempts = 0;
            client.UseConnectionRetryFilter(async (_, token) =>
            {
                await Task.Delay(settings.RetryDelayFor(attempts++), clock, token).ConfigureAwait(false);
                return true;
            });
            client.AddGatewayCountChangedHandler((_, change) => link.Gateways(change.NumberOfConnectedGateways > 0));
            client.UseTls(certificate, options =>
            {
                options.RemoteCertificateMode = RemoteCertificateMode.RequireCertificate;
                options.RemoteCertificateValidation = (remote, _, _) => Admit(validator.Validate(remote), view);
            });
        });
        return new OrleansPoolClient(poolId, builder.Build(), view, link, certificates, new DateTimeOffset(certificate.NotAfter.ToUniversalTime()), new DateTimeOffset(ca.NotAfter.ToUniversalTime()), settings.StopBudget, loggers.CreateLogger<OrleansPoolClient>());
    }

    private static bool Admit(CertificateVerdict verdict, PoolClientView view)
    {
        view.SetRefusal(verdict is CertificateVerdict.Refused refused ? $"{refused.Reason} (subject {refused.Subject ?? "none"})" : null);
        return verdict is CertificateVerdict.Accepted;
    }
}
