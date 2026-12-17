using Microsoft.Extensions.Logging;
using Orleans.Configuration;
using Orleans.Connections.Security;
using Orleans.Hosting;
using Reeve.PluginHost.Grains.PoolCluster;

namespace Reeve.PluginHost.Cluster;

internal static partial class PoolSiloTls
{
    private const string GatewayPort = "gateway";
    private const string SiloPort = "silo";

    public static void Configure(ISiloBuilder silo, PoolIdentity identity, ILogger logger)
    {
        var gateway = Options(identity, identity.SiloValidator(), GatewayPort, logger);
        var peer = Options(identity, identity.PeerValidator(), SiloPort, logger);
        silo.Configure<SiloConnectionOptions>(options =>
        {
            options.ConfigureGatewayInboundConnection(builder => builder.UseServerTls(gateway));
            options.ConfigureSiloInboundConnection(builder => builder.UseServerTls(peer));
            options.ConfigureSiloOutboundConnection(builder => builder.UseClientTls(peer));
        });
    }

    private static TlsOptions Options(PoolIdentity identity, PoolCertificateValidator validator, string port, ILogger logger) => new()
    {
        LocalCertificate = identity.Certificate,
        RemoteCertificateMode = RemoteCertificateMode.RequireCertificate,
        ClientCertificateMode = RemoteCertificateMode.RequireCertificate,
        RemoteCertificateValidation = (certificate, _, _) => Admit(validator.Validate(certificate), port, logger),
    };

    private static bool Admit(CertificateVerdict verdict, string port, ILogger logger)
    {
        if (verdict is CertificateVerdict.Refused refused)
        {
            LogRefused(logger, port, refused.Reason.ToString(), refused.Subject ?? "none");
            return false;
        }

        return true;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The {Port} port of the pool refused a connection: its certificate was refused as {Reason} (subject {Subject}).")]
    private static partial void LogRefused(ILogger logger, string port, string reason, string subject);
}
