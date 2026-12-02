using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Egress;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Security;

public sealed class SsrfGuard(
    IOptions<SsrfGuardOptions> options,
    ILogger<SsrfGuard> logger,
    IHostTlsTrust hostTlsTrust,
    CertificateRejectionAlertReporter tlsRejections,
    Reeve.Infrastructure.Repositories.RepositoryHostPolicy? repositoryHostPolicy = null,
    IEgressAllowlistProvider? allowlistProvider = null)
{
    private readonly Reeve.Infrastructure.Repositories.RepositoryHostPolicy _repositoryHostPolicy =
        repositoryHostPolicy ?? new Reeve.Infrastructure.Repositories.RepositoryHostPolicy(
            Options.Create(new Reeve.Infrastructure.Repositories.RepositoryHostPolicyOptions()));

    public const string NotificationWebhookClientName = "notification-webhook";

    private readonly SsrfGuardOptions _options = options.Value;

    private readonly IEgressAllowlistProvider _allowlist =
        allowlistProvider ?? new EgressAllowlistProvider();

    private static readonly HashSet<string> AllowedSchemes = new(StringComparer.OrdinalIgnoreCase) { "http", "https" };

    internal Func<string, CancellationToken, Task<IPAddress[]>> ResolveHost { get; init; } = Dns.GetHostAddressesAsync;

    public TimeSpan ConnectTimeout => _options.ConnectTimeout;

    public TimeSpan RequestTimeout => _options.RequestTimeout;

    public void ValidateUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            throw new SsrfBlockedException(
                SsrfBlockReason.NotAbsoluteUri, host: string.Empty, port: null, resolvedIp: null,
                "Invalid URL: must be an absolute URI.");

        if (!AllowedSchemes.Contains(uri.Scheme))
            throw new SsrfBlockedException(
                SsrfBlockReason.NonHttpScheme, uri.Host, uri.Port, resolvedIp: null,
                $"URL scheme '{uri.Scheme}' is not allowed. Only http and https are permitted.");

        if (!string.IsNullOrEmpty(uri.UserInfo))
            throw new SsrfBlockedException(
                SsrfBlockReason.EmbeddedCredentials, uri.Host, uri.Port, resolvedIp: null,
                "URLs with embedded credentials are not allowed.");

        var snapshot = _allowlist.Current;
        if (snapshot.RestrictsHosts && !snapshot.AllowedHostPatterns.Any(p => p.Matches(uri.Host, uri.Port)))
            throw new SsrfBlockedException(
                SsrfBlockReason.HostNotAllowlisted, uri.Host, uri.Port, resolvedIp: null,
                $"Host '{uri.Host}' is not in the configured allowlist.");
    }

    public bool IsHostAllowed(string host)
    {
        var snapshot = _allowlist.Current;
        return snapshot.AllowedHostPatterns.Any(p => p.MatchesHost(host))
            || snapshot.AllowedPrivateHostPatterns.Any(p => p.MatchesHost(host))
            || _repositoryHostPolicy.IsFirstPartyEgressHost(host);
    }

    public bool IsBlockedAddress(IPAddress address)
    {
        var normalized = EgressAddresses.Normalize(address);
        if (_allowlist.Current.AllowedAddresses.Contains(normalized))
            return false;

        return EgressAddresses.Classify(normalized) != EgressAddressClass.Public;
    }

    public bool IsConnectBlocked(IPAddress address, bool operatorHostEscape)
    {
        if (!operatorHostEscape)
            return IsBlockedAddress(address);

        var normalized = EgressAddresses.Normalize(address);
        return EgressAddresses.Classify(normalized) is EgressAddressClass.CloudMetadata or EgressAddressClass.LinkLocal
            && !_allowlist.Current.AllowedAddresses.Contains(normalized);
    }

    public bool IsConnectBlocked(IPAddress address, bool operatorHostEscape, bool privateNetworkOpen)
        => IsConnectBlocked(address, operatorHostEscape || (privateNetworkOpen && IsPrivateNetwork(address)));

    private static bool IsPrivateNetwork(IPAddress address)
        => EgressAddresses.Classify(address) is EgressAddressClass.Lan or EgressAddressClass.Loopback;

    public bool IsPluginConnectBlocked(PluginConnectPolicy policy, string host, int port, IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var normalized = EgressAddresses.Normalize(address);
        var snapshot = _allowlist.Current;
        if (snapshot.AllowedAddresses.Contains(normalized))
            return false;

        return EgressAddresses.Classify(normalized) switch
        {
            EgressAddressClass.Public => false,
            EgressAddressClass.Lan => policy.LanOnlyThroughOwnerAddresses
                && !policy.Scope.AdmitsLanThroughOwner(host, port)
                && !snapshot.AllowedPrivateHostPatterns.Any(p => p.MatchesHost(host)),
            _ => true,
        };
    }

    public Task<Socket> ConnectCheckedAsync(string host, int port, PluginConnectPolicy? pluginEgress, CancellationToken cancellationToken)
        => ConnectCheckedAsync(host, port, pluginEgress, privateNetworkOpen: false, cancellationToken);

    public async Task<Socket> ConnectCheckedAsync(string host, int port, PluginConnectPolicy? pluginEgress, bool privateNetworkOpen, CancellationToken cancellationToken)
    {
        var addresses = TryParseAddressLiteral(host, out var literal)
            ? [literal]
            : await ResolveHost(host, cancellationToken);
        if (addresses.Length == 0)
            throw new SsrfBlockedException(
                SsrfBlockReason.DnsUnresolvable, host, port, resolvedIp: null,
                $"Could not resolve host '{host}'.");

        var operatorHostEscape = pluginEgress is null && IsHostAllowed(host);
        foreach (var address in addresses)
        {
            var blocked = pluginEgress is null
                ? IsConnectBlocked(address, operatorHostEscape, privateNetworkOpen)
                : IsPluginConnectBlocked(pluginEgress, host, port, address);
            if (blocked)
            {
                logger.LogWarning("[SSRF guard] Blocked egress to {Host} ({Address}).", host, address);
                throw new SsrfBlockedException(
                    SsrfBlockReason.BlockedPrivateIp, host, port, address,
                    $"Connection to '{host}' ({address}) is blocked by the SSRF egress guard.");
            }
        }

        Exception? lastConnectError = null;
        foreach (var address in addresses)
        {
            var candidate = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await candidate.ConnectAsync(ConnectTarget(address), port, cancellationToken);
                return candidate;
            }
            catch (Exception ex)
            {
                candidate.Dispose();
                if (ex is OperationCanceledException)
                    throw;
                lastConnectError = ex;
            }
        }

        throw lastConnectError ?? new SocketException((int)SocketError.HostUnreachable);
    }

    private static bool TryParseAddressLiteral(string host, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IPAddress? address)
    {
        var literal = host.Length > 2 && host[0] == '[' && host[^1] == ']'
            ? Uri.UnescapeDataString(host[1..^1])
            : host;
        return IPAddress.TryParse(literal, out address);
    }

    private static IPAddress ConnectTarget(IPAddress address)
        => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    public SocketsHttpHandler CreateGuardedHandler(TimeSpan connectTimeout, TimeSpan overallTimeout, bool allowAutoRedirect = true, PluginConnectPolicy? pluginEgress = null, IReadOnlyDictionary<string, PluginTrustedCertificate>? trustedCertificates = null, string tlsSubsystem = "core:outbound", bool privateNetworkOpen = false)
    {
        if (privateNetworkOpen && pluginEgress is not null)
            throw new ArgumentException("The private network is opened only for core egress; plugin egress follows its own address rule.", nameof(privateNetworkOpen));
        var guard = this;
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = connectTimeout,
            AllowAutoRedirect = allowAutoRedirect,
            UseCookies = false,
            UseProxy = pluginEgress is null,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = tlsRejections.Wrap(tlsSubsystem, hostTlsTrust.ValidationCallback),
            }.WithoutSessionResumption(),
            ConnectCallback = async (context, cancellationToken) =>
            {
                var host = context.DnsEndPoint.Host;
                var connected = await guard.ConnectCheckedAsync(host, context.DnsEndPoint.Port, pluginEgress, privateNetworkOpen, cancellationToken);

                Stream stream = new NetworkStream(connected, ownsSocket: true);

                if (trustedCertificates is { Count: > 0 }
                    && context.InitialRequestMessage.RequestUri is { Scheme: "https" }
                    && PluginCertificatePinning.TryGetPin(trustedCertificates, host, out _))
                {
                    var ssl = new SslStream(stream, leaveInnerStreamOpen: false,
                        userCertificateValidationCallback: tlsRejections.Wrap(tlsSubsystem, (_, cert, _, errors) =>
                            PluginCertificatePinning.ShouldAccept(host, cert as X509Certificate2, errors, trustedCertificates)));
                    try
                    {
                        await ssl.AuthenticateAsClientAsync(
                            new SslClientAuthenticationOptions { TargetHost = host }.WithoutSessionResumption(), cancellationToken);
                    }
                    catch
                    {
                        await ssl.DisposeAsync();
                        throw;
                    }

                    return ssl;
                }

                return stream;
            }
        };
        return handler;
    }
}
