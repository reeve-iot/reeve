using System.Net;
using System.Net.Security;
using System.Net.WebSockets;
using Microsoft.Extensions.Logging;
using Reeve.Egress;
using Reeve.Infrastructure.Security;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Workloads.HostBootstrap;

public sealed record GatewayUpgradeOutcome(bool Reachable, bool? UpgradeSupported, string Detail)
{
    public static GatewayUpgradeOutcome Upgraded() => new(true, true, "WebSocket upgrade accepted by the gateway.");

    public static GatewayUpgradeOutcome AuthRejected(string detail) => new(true, true, detail);

    public static GatewayUpgradeOutcome ReachableNoUpgrade(string detail) => new(true, false, detail);

    public static GatewayUpgradeOutcome ReachableUpgradeUnchecked(string detail) => new(true, null, detail);

    public static GatewayUpgradeOutcome Unreachable(string detail) => new(false, false, detail);
}

public interface IGatewayUpgradeProbe
{
    Task<GatewayUpgradeOutcome> TryUpgradeAsync(Uri gatewayUrl, CancellationToken cancellationToken);
}

public sealed partial class ClientWebSocketGatewayUpgradeProbe : IGatewayUpgradeProbe
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    private readonly ILogger<ClientWebSocketGatewayUpgradeProbe> logger;
    private readonly TimeSpan timeout;
    private readonly IHostTlsTrust hostTlsTrust;
    private readonly TimeProvider time;

    public ClientWebSocketGatewayUpgradeProbe(ILogger<ClientWebSocketGatewayUpgradeProbe> logger, IHostTlsTrust hostTlsTrust)
        : this(logger, DefaultTimeout, hostTlsTrust)
    {
    }

    public ClientWebSocketGatewayUpgradeProbe(
        ILogger<ClientWebSocketGatewayUpgradeProbe> logger, TimeSpan timeout, IHostTlsTrust hostTlsTrust)
        : this(logger, timeout, hostTlsTrust, TimeProvider.System)
    {
    }

    public ClientWebSocketGatewayUpgradeProbe(
        ILogger<ClientWebSocketGatewayUpgradeProbe> logger, TimeSpan timeout, IHostTlsTrust hostTlsTrust, TimeProvider time)
    {
        this.time = time ?? throw new ArgumentNullException(nameof(time));
        this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
        this.timeout = timeout > TimeSpan.Zero ? timeout : DefaultTimeout;
        this.hostTlsTrust = hostTlsTrust ?? throw new ArgumentNullException(nameof(hostTlsTrust));
    }

    public async Task<GatewayUpgradeOutcome> TryUpgradeAsync(Uri gatewayUrl, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(gatewayUrl);

        using var deadline = new CancellationTokenSource(timeout, time);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);

        using var socket = new ClientWebSocket();
        socket.Options.CollectHttpResponseDetails = true;
        using var invoker = new HttpMessageInvoker(new SocketsHttpHandler
        {
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = hostTlsTrust.ValidationCallback,
            }.WithoutSessionResumption(),
        });
        try
        {
            await socket.ConnectAsync(gatewayUrl, invoker, timeoutCts.Token).ConfigureAwait(false);
            await TryCloseAsync(socket, cancellationToken).ConfigureAwait(false);
            return GatewayUpgradeOutcome.Upgraded();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return GatewayUpgradeOutcome.Unreachable(
                $"No WebSocket handshake response within {timeout.TotalSeconds:0.#}s — the gateway is unreachable.");
        }
        catch (WebSocketException ex)
        {
            return Classify(socket.HttpStatusCode, ex.Message);
        }
        catch (Exception ex)
        {
            LogUpgradeProbeFailed(logger, ex, gatewayUrl);
            return GatewayUpgradeOutcome.Unreachable(ex.Message);
        }
    }

    private static GatewayUpgradeOutcome Classify(HttpStatusCode status, string failureMessage)
    {
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return GatewayUpgradeOutcome.AuthRejected(
                $"Gateway answered {(int)status} {status} at the base URL — reachable, and it requires " +
                "authentication (the probe carried no token).");
        }

        if (status == HttpStatusCode.SwitchingProtocols)
        {
            return GatewayUpgradeOutcome.ReachableNoUpgrade(
                $"Gateway answered 101 Switching Protocols but the WebSocket handshake did not complete — {failureMessage}");
        }

        if (status != 0)
        {
            return GatewayUpgradeOutcome.ReachableUpgradeUnchecked(
                $"Gateway answered {(int)status} {status} — reachable, but the probe dials the base URL only, not the " +
                "workload WebSocket route, so it says nothing about the upgrade.");
        }

        return GatewayUpgradeOutcome.Unreachable(failureMessage);
    }

    private async Task TryCloseAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        if (socket.State != WebSocketState.Open)
        {
            return;
        }

        try
        {
            using var closeDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(2), time);
            using var closeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, closeDeadline.Token);
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "reeve-probe", closeCts.Token).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Manual gateway WS-upgrade probe failed to reach {GatewayUrl}.")]
    private static partial void LogUpgradeProbeFailed(ILogger logger, Exception exception, Uri gatewayUrl);
}
