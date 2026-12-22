using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.OrleansStore;
using Reeve.Infrastructure.Plugins.Pools.ClusterStore;

namespace Reeve.Infrastructure.BackendCluster;

internal sealed class BackendSiloLauncher(
    IPoolCertificateAuthority authority,
    IOptions<BackendClusterOptions> options,
    IOptions<OrleansDatabaseOptions> database,
    IConfiguration configuration,
    IServiceProvider main,
    IEnumerable<BackendSiloForward> forwards,
    IEnumerable<BackendSiloExtension> extensions,
    ILoggerFactory loggers)
{
    public async Task<IBackendSiloRun> LaunchAsync(CancellationToken cancellationToken)
    {
        var connectionString = database.Value.ConnectionString
            ?? throw new InvalidOperationException(
                $"The cluster store has no connection string: set ConnectionStrings:{OrleansDatabaseOptions.ConnectionStringName} or ConnectionStrings:{OrleansDatabaseOptions.PrimaryConnectionStringName}.");
        if (BackendAdvertisement.Choose(options.Value.ParsedAdvertisedAddress(), BackendAdvertisement.ReadHostAddresses())
            is not BackendAdvertisementChoice.Advertised advertised)
        {
            throw new BackendSiloNoAddressException(BackendAdvertisementChoice.NoAddress.Text);
        }

        var issued = await authority.IssueBackendSiloAsync(cancellationToken).ConfigureAwait(false);
        var certificate = issued.LoadCertificate();
        var ca = issued.LoadCaCertificate();
        var plan = new BackendSiloPlan(
            BackendClusterIds.SiloNamePrefix + ReplicaIdResolver.Require(configuration),
            advertised.Address,
            options.Value.SiloPort,
            connectionString,
            certificate,
            ca,
            main,
            forwards.Select(forward => forward.ServiceType).ToList(),
            loggers,
            BackendSilo.GrainAssemblies,
            silo =>
            {
                foreach (var extension in extensions)
                {
                    extension.Extend(silo);
                }
            });
        return await BackendSilo.StartAsync(plan, cancellationToken).ConfigureAwait(false);
    }
}
