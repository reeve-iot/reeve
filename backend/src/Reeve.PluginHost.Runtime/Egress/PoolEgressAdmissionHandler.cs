using Reeve.PluginAbstractions;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.PluginHost.Egress;

internal sealed class AdmittedEndpoints
{
    public const int Capacity = 1024;

    private readonly Lock gate = new();
    private readonly HashSet<Endpoint> admitted = [];
    private readonly HashSet<Endpoint> secureEndpoints = [];

    public bool Admits(string host, int port, bool secure)
    {
        var endpoint = new Endpoint(host.ToLowerInvariant(), port);
        lock (gate)
        {
            if (!admitted.Contains(endpoint))
            {
                return false;
            }

            if (secure)
            {
                secureEndpoints.Add(endpoint);
            }

            return true;
        }
    }

    public void Remember(string host, int port, bool secure)
    {
        var endpoint = new Endpoint(host.ToLowerInvariant(), port);
        lock (gate)
        {
            if (admitted.Count >= Capacity && !admitted.Contains(endpoint))
            {
                return;
            }

            admitted.Add(endpoint);
            if (secure)
            {
                secureEndpoints.Add(endpoint);
            }
        }
    }

    public bool TryGetSecurePort(string host, out int port)
    {
        var name = host.ToLowerInvariant();
        lock (gate)
        {
            var matches = secureEndpoints.Where(endpoint => endpoint.Host == name).Take(2).ToList();
            port = matches.Count == 1 ? matches[0].Port : 0;
            return matches.Count == 1;
        }
    }

    private readonly record struct Endpoint(string Host, int Port);
}

internal sealed class PoolEgressAdmissionHandler(Guid instanceId, HostCalls calls, AdmittedEndpoints admitted) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await AdmitAsync(request.RequestUri ?? throw new InvalidOperationException("Request URI is required."), cancellationToken).ConfigureAwait(false);
        return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    internal async Task AdmitAsync(Uri uri, CancellationToken cancellationToken)
    {
        var host = uri.IdnHost;
        var port = uri.Port;
        var secure = uri.Scheme == Uri.UriSchemeHttps;
        if (admitted.Admits(host, port, secure))
        {
            return;
        }

        EgressAdmitResponse answer;
        try
        {
            answer = await calls.CallAsync(
                    EgressTargets.Admit,
                    new EgressAdmitRequest(instanceId, host, port),
                    PoolEgressJson.Default.EgressAdmitRequest,
                    PoolEgressJson.Default.EgressAdmitResponse,
                    cancellationToken,
                    PoolDeadlines.Call)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HttpRequestException("The backend could not be asked whether the host may be reached.", exception);
        }

        if (!answer.Admitted)
        {
            throw new PluginEgressNotAllowedException(uri.Host);
        }

        admitted.Remember(host, port, secure);
    }
}
