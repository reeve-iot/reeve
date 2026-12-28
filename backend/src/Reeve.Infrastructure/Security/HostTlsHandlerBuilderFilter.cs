using Microsoft.Extensions.Http;
using Reeve.Egress;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Security;

public sealed class HostTlsHandlerBuilderFilter(IHostTlsTrust hostTlsTrust, CertificateRejectionAlertReporter reporter) : IHttpMessageHandlerBuilderFilter
{
    public Action<HttpMessageHandlerBuilder> Configure(Action<HttpMessageHandlerBuilder> next) => builder =>
    {
        next(builder);
        var subsystem = string.IsNullOrEmpty(builder.Name) ? "http-client" : builder.Name;
        if (builder.PrimaryHandler is ConnectionCloseHandler split)
        {
            foreach (var sockets in split.Sockets)
            {
                Trust(sockets, subsystem);
            }
        }
        else
        {
            Trust(builder.PrimaryHandler, subsystem);
        }
    };

    private void Trust(HttpMessageHandler handler, string subsystem)
    {
        switch (handler)
        {
            case SocketsHttpHandler { SslOptions: { RemoteCertificateValidationCallback: null, CertificateChainPolicy: null } } sockets:
                sockets.SslOptions.RemoteCertificateValidationCallback = reporter.Wrap(subsystem, hostTlsTrust.ValidationCallback);
                sockets.SslOptions.WithoutSessionResumption();
                break;
            case HttpClientHandler { ServerCertificateCustomValidationCallback: null } classic:
                var wrapped = reporter.Wrap(subsystem, hostTlsTrust.ValidationCallback);
                classic.ServerCertificateCustomValidationCallback = (request, certificate, chain, errors) => wrapped(request, certificate, chain, errors);
                break;
        }
    }
}
