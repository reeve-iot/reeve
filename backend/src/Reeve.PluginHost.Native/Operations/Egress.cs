using System.Net.Security;
using Reeve.Egress;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Egress;
using Reeve.PluginNative;

namespace Reeve.PluginHost.Native;

internal sealed class EgressOperations : OperationGroup
{
    public override void Register(OperationRegistry operations)
    {
        operations.Handle(NativeOperations.EgressProxy, (host, _, _) => Task.FromResult(ProxyOf(Egress(host))));
        operations.Handle(NativeOperations.TlsTrust, async (host, _, token) =>
            new TlsTrustResponse(await ((PoolTlsTrust)host.Service<IHostTlsTrust>(NativeServices.TlsTrust)).RootsPemAsync(token).ConfigureAwait(false)));
        operations.Handle(NativeOperations.TlsAccepted, (host, request, _) =>
        {
            Egress(host).Reports.Accepted(request.Host, request.Port);
            return Task.CompletedTask;
        });
        operations.Handle(NativeOperations.TlsRejected, (host, request, _) =>
        {
            Egress(host).Reports.Rejected(request.Host, request.Port, RejectionOf(request));
            return Task.CompletedTask;
        });
    }

    private static PoolHttpEgress Egress(NativeHost host) => (PoolHttpEgress)host.Service<IHttpEgress>(NativeServices.HttpEgress);

    private static EgressProxyResponse ProxyOf(PoolHttpEgress egress)
    {
        var proxy = egress.ReachableProxy();
        return new EgressProxyResponse(proxy.ProxyHost, proxy.ProxyPort, proxy.Username, proxy.Password, proxy.ConnectTimeoutMs, proxy.MaxResponseContentBufferBytes);
    }

    private static TlsRejection RejectionOf(TlsRejectedRequest request) =>
        new(
            request.Issuer,
            request.Problems.Aggregate(SslPolicyErrors.None, (all, problem) => all | ErrorOf(problem)),
            request.ChainStatus ?? [],
            request.Subject,
            request.NotBefore,
            request.NotAfter,
            request.ThumbprintSha256);

    private static SslPolicyErrors ErrorOf(TlsProblem problem) => problem switch
    {
        TlsProblem.NotAvailable => SslPolicyErrors.RemoteCertificateNotAvailable,
        TlsProblem.NameMismatch => SslPolicyErrors.RemoteCertificateNameMismatch,
        _ => SslPolicyErrors.RemoteCertificateChainErrors,
    };
}
