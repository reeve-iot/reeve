using System.Net.Security;
using Microsoft.Extensions.Options;
using Reeve.Egress;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Security;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Egress;

internal sealed class EgressHostEndpoints(
    HostEndpoints endpoints,
    ITlsRejectionSink tlsRejections,
    IOptions<TlsOptions> tlsOptions) : IPoolHostEndpoints
{
    public const int MaxHostLength = 255;
    public const int MaxCertificateTextLength = 1024;
    public const int MaxThumbprintLength = 128;
    public const int MaxChainStatusLength = 64;
    public const int MaxChainStatusCount = 16;
    public const string UnknownHost = "unknown";

    private const int PolicyErrorMask = (int)SslPolicyErrors.RemoteCertificateNotAvailable
        | (int)SslPolicyErrors.RemoteCertificateNameMismatch
        | (int)SslPolicyErrors.RemoteCertificateChainErrors;

    private readonly Lazy<string> rootsPem = new(() => ListedRootsPem(tlsOptions.Value));

    public void Register(PoolSession session, PoolReplicaId replicaId)
    {
        var json = PoolEgressJson.Default;

        endpoints.Handle(session, replicaId, EgressTargets.Admit, json.EgressAdmitRequest, json.EgressAdmitResponse, request => request.InstanceId, AdmitAsync);
        endpoints.Handle(session, replicaId, EgressTargets.TlsRoots, PoolPluginJson.Default.InstanceRef, json.TlsRootsResponse, request => request.InstanceId, RootsAsync);
        endpoints.Handle(session, replicaId, EgressTargets.TlsRejected, json.TlsRejectedRequest, PoolProtocolJson.Default.PoolEmpty, request => request.InstanceId, RejectedAsync);
        endpoints.Handle(session, replicaId, EgressTargets.TlsAccepted, json.TlsAcceptedRequest, PoolProtocolJson.Default.PoolEmpty, request => request.InstanceId, AcceptedAsync);
    }

    private static Task<EgressAdmitResponse> AdmitAsync(PooledBinding binding, EgressAdmitRequest request, CancellationToken cancellationToken)
    {
        var gate = HostEndpoints.Facade<PluginEgressGate>(binding);
        RequireHost(request.Host);
        if (request.Port is < 1 or > 65535)
        {
            throw new ArgumentException($"The port {request.Port} is outside 1 to 65535.");
        }

        var admitted = gate.Admits(request.Host, request.Port);
        if (!admitted)
        {
            gate.HostRefused(request.Host, request.Port);
        }

        return Task.FromResult(new EgressAdmitResponse(admitted));
    }

    private Task<TlsRootsResponse> RootsAsync(PooledBinding binding, InstanceRef request, CancellationToken cancellationToken) =>
        Task.FromResult(new TlsRootsResponse(rootsPem.Value));

    private Task<PoolEmpty> RejectedAsync(PooledBinding binding, TlsRejectedRequest request, CancellationToken cancellationToken)
    {
        var gate = HostEndpoints.Facade<PluginEgressGate>(binding);
        RequireLength(request.Host, MaxHostLength, "host");
        RequireLength(request.Issuer, MaxCertificateTextLength, "issuer");
        RequireLength(request.Subject, MaxCertificateTextLength, "subject");
        RequireLength(request.ThumbprintSha256, MaxThumbprintLength, "thumbprint");
        if (request.ChainStatus.Count > MaxChainStatusCount)
        {
            throw new ArgumentException($"The chain status lists more than {MaxChainStatusCount} entries.");
        }

        foreach (var status in request.ChainStatus)
        {
            RequireLength(status, MaxChainStatusLength, "chain status");
        }

        if (request.PolicyErrors <= 0 || (request.PolicyErrors & ~PolicyErrorMask) != 0)
        {
            throw new ArgumentException("The policy errors are not a combination of the SSL policy errors.");
        }

        var rejection = new TlsRejection(
            request.Issuer,
            (SslPolicyErrors)request.PolicyErrors,
            request.ChainStatus,
            request.Subject,
            request.NotBefore,
            request.NotAfter,
            request.ThumbprintSha256);
        var host = string.IsNullOrWhiteSpace(request.Host) ? UnknownHost : EgressHostName.Normalize(request.Host);
        tlsRejections.Report(gate.TlsSubsystem, host, rejection);
        return Task.FromResult(new PoolEmpty());
    }

    private Task<PoolEmpty> AcceptedAsync(PooledBinding binding, TlsAcceptedRequest request, CancellationToken cancellationToken)
    {
        var gate = HostEndpoints.Facade<PluginEgressGate>(binding);
        RequireHost(request.Host);
        if (tlsRejections.HasOpenRejections)
        {
            tlsRejections.Accepted(gate.TlsSubsystem, EgressHostName.Normalize(request.Host));
        }

        return Task.FromResult(new PoolEmpty());
    }

    private static string ListedRootsPem(TlsOptions options)
    {
        var roots = TlsOptions.LoadCertificates(options.TrustedCaCertificates);
        try
        {
            return string.Concat(roots.Select(root => root.ExportCertificatePem() + "\n"));
        }
        finally
        {
            foreach (var root in roots)
            {
                root.Dispose();
            }
        }
    }

    private static void RequireHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            throw new ArgumentException("The host is empty.");
        }

        RequireLength(host, MaxHostLength, "host");
    }

    private static void RequireLength(string? value, int maximum, string name)
    {
        if (value is not null && value.Length > maximum)
        {
            throw new ArgumentException($"The {name} is longer than {maximum} characters.");
        }
    }
}
