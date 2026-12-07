using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Egress;
using Reeve.PluginPackaging.Hosts;

namespace Reeve.Infrastructure.Security;

public sealed class CertificateRejectionAlertReporter(ITlsRejectionSink sink, ILogger<CertificateRejectionAlertReporter> logger)
{
    public static CertificateRejectionAlertReporter None { get; } = new(
        new LoggedTlsRejectionSink(NullLogger<LoggedTlsRejectionSink>.Instance), NullLogger<CertificateRejectionAlertReporter>.Instance);

    public RemoteCertificateValidationCallback Wrap(string subsystem, RemoteCertificateValidationCallback validation)
    {
        var name = string.IsNullOrWhiteSpace(subsystem) ? "http-client" : subsystem;
        return (sender, certificate, chain, errors) =>
        {
            var accepted = validation(sender, certificate, chain, errors);
            if (accepted) Accepted(name, sender);
            else Report(name, sender, certificate, chain, errors);
            return accepted;
        };
    }

    private void Accepted(string subsystem, object sender)
    {
        try
        {
            if (!sink.HasOpenRejections) return;
            var host = HostOf(sender);
            if (host != "unknown") sink.Accepted(subsystem, host);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "An accepted certificate of {Subsystem} could not be matched to an open rejection.", subsystem);
        }
    }

    private void Report(string subsystem, object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        try
        {
            sink.Report(subsystem, HostOf(sender), TlsRejection.Capture(certificate, chain, errors));
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "A certificate rejection by {Subsystem} could not be reported.", subsystem);
        }
    }

    private static string HostOf(object sender)
    {
        var host = sender switch
        {
            SslStream stream => stream.TargetHostName,
            HttpRequestMessage request => request.RequestUri?.IdnHost,
            string name => name,
            _ => null,
        };
        return string.IsNullOrWhiteSpace(host) ? "unknown" : DnsHostName.Normalize(host);
    }
}
