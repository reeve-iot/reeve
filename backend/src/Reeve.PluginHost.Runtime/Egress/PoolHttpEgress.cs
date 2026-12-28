using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;
using Reeve.Egress;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.PluginHost.Egress;

internal sealed class PoolHttpEgress : IHttpEgress, IAsyncDisposable
{
    public static readonly TimeSpan ConnectionLifetime = TimeSpan.FromMinutes(5);

    private readonly Guid instanceId;
    private readonly PoolEgressSettings settings;
    private readonly HostCalls calls;
    private readonly IReplicaView replicas;
    private readonly ILogger logger;
    private readonly PoolTlsTrust trust;
    private readonly PoolTlsReports reports;
    private readonly TimeProvider timeProvider;
    private readonly Func<SocketsHttpHandler, HttpMessageHandler> transport;
    private readonly AdmittedEndpoints admitted = new();
    private readonly Lock gate = new();
    private HttpMessageHandler? shared;
    private bool disposed;

    public PoolHttpEgress(
        Guid instanceId,
        PoolEgressSettings settings,
        HostCalls calls,
        IReplicaView replicas,
        ILogger logger,
        PoolTlsTrust trust,
        PoolTlsReports reports,
        TimeProvider timeProvider,
        Func<SocketsHttpHandler, HttpMessageHandler> transport)
    {
        this.transport = transport;
        this.instanceId = instanceId;
        this.settings = settings;
        this.calls = calls;
        this.replicas = replicas;
        this.logger = logger;
        this.trust = trust;
        this.reports = reports;
        this.timeProvider = timeProvider;
    }

    internal PoolTlsReports Reports => reports;

    internal PoolEgressSettings ReachableProxy() =>
        new PoolEgressProxyAddress(settings, instanceId, replicas).Current() is { } address
            ? settings with { ProxyHost = address.DnsSafeHost, ProxyPort = address.Port }
            : throw PoolEgressProxyHandler.Unreachable();

    internal static HttpMessageHandler SocketsTransport(SocketsHttpHandler sockets) => sockets;

    public HttpClient CreateHttpClient(PluginHttpClientOptions? options = null)
    {
        options ??= new PluginHttpClientOptions();
        var pins = options.TrustedCertificates is { Count: > 0 } trusted ? trusted : null;
        HttpMessageHandler chain;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            chain = pins is null ? shared ??= BuildChain(null) : BuildChain(pins);
        }

        var client = new HttpClient(chain, disposeHandler: pins is not null)
        {
            MaxResponseContentBufferSize = settings.MaxResponseContentBufferBytes,
        };
        if (options.Timeout is { } timeout)
        {
            client.Timeout = timeout;
        }

        return client;
    }

    internal async Task AdmitAsync(Uri uri, CancellationToken cancellationToken)
    {
        using var admission = new PoolEgressAdmissionHandler(instanceId, calls, admitted);
        await admission.AdmitAsync(uri, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync()
    {
        HttpMessageHandler? closing;
        lock (gate)
        {
            disposed = true;
            closing = shared;
            shared = null;
        }

        closing?.Dispose();
        return ValueTask.CompletedTask;
    }

    private SafeRedirectHandler BuildChain(IReadOnlyDictionary<string, PluginTrustedCertificate>? pins)
    {
        var proxy = new PoolEgressProxyAddress(settings, instanceId, replicas);
        var connections = new ConnectionCloseHandler(() => new SocketsHttpHandler
        {
            Proxy = proxy,
            UseProxy = true,
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromMilliseconds(settings.ConnectTimeoutMs),
            PooledConnectionLifetime = ConnectionLifetime,
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (sender, certificate, chain, errors) => Validate(sender, certificate, chain, errors, pins),
            }.WithoutSessionResumption(),
        }, transport);
        var versionCap = new TcpHttpVersionHandler { InnerHandler = connections };
        var admission = new PoolEgressAdmissionHandler(instanceId, calls, admitted) { InnerHandler = new PoolEgressProxyHandler(proxy) { InnerHandler = versionCap } };
        var logging = new PoolHttpCallLogHandler(logger, timeProvider, proxy) { InnerHandler = admission };
        return new SafeRedirectHandler { InnerHandler = logging };
    }

    private bool Validate(
        object sender,
        X509Certificate? certificate,
        X509Chain? chain,
        SslPolicyErrors errors,
        IReadOnlyDictionary<string, PluginTrustedCertificate>? pins)
    {
        var host = (sender as SslStream)?.TargetHostName ?? string.Empty;
        using var owned = certificate is null or X509Certificate2 ? null : X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        var leaf = certificate as X509Certificate2 ?? owned;
        var accepted = PluginCertificatePinning.TryGetPin(pins, host, out _)
            ? PluginCertificatePinning.ShouldAccept(host, leaf, errors, pins)
            : trust.IsTrusted(leaf, chain, errors);
        if (host.Length > 0 && admitted.TryGetSecurePort(host, out var port))
        {
            if (accepted)
            {
                reports.Accepted(host, port);
            }
            else
            {
                reports.Rejected(host, port, TlsRejection.Capture(certificate, chain, errors));
            }
        }

        return accepted;
    }
}
