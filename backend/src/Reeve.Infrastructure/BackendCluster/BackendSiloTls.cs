using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;
using Orleans.Configuration;
using Orleans.Connections.Security;
using Orleans.Hosting;
using Reeve.PluginHost.Grains.PoolCluster;

namespace Reeve.Infrastructure.BackendCluster;

internal static partial class BackendSiloTls
{
    public static void Configure(ISiloBuilder silo, X509Certificate2 certificate, PoolCertificateValidator validator, ILogger logger)
    {
        var options = Options(certificate, validator, logger);
        silo.Configure<SiloConnectionOptions>(connection =>
        {
            connection.ConfigureSiloInboundConnection(builder => builder.UseServerTls(options));
            connection.ConfigureSiloOutboundConnection(builder => builder.UseClientTls(options));
        });
    }

    private static TlsOptions Options(X509Certificate2 certificate, PoolCertificateValidator validator, ILogger logger) => new()
    {
        LocalCertificate = certificate,
        RemoteCertificateMode = RemoteCertificateMode.RequireCertificate,
        ClientCertificateMode = RemoteCertificateMode.RequireCertificate,
        RemoteCertificateValidation = (remote, _, _) => Admit(validator.Validate(remote), logger),
    };

    internal static bool Admit(CertificateVerdict verdict, ILogger logger)
    {
        if (verdict is CertificateVerdict.Refused refused)
        {
            LogRefused(logger, refused.Reason.ToString(), refused.Subject ?? "none");
            return false;
        }

        return true;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The silo port of the backend cluster refused a connection: its certificate was refused as {Reason} (subject {Subject}).")]
    private static partial void LogRefused(ILogger logger, string reason, string subject);
}
