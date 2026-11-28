using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Workloads.HostBootstrap;

public sealed record ManualGatewayProbeResult
{
    public required bool GatewayReachable { get; init; }

    public required bool? WebSocketUpgradeSupported { get; init; }

    public required IReadOnlyList<string> Warnings { get; init; }

    public string? Message { get; init; }
}

public sealed class ManualGatewayProbe(IGatewayUpgradeProbe upgradeProbe, ILogger<ManualGatewayProbe> logger)
{
    private readonly IGatewayUpgradeProbe upgradeProbe = upgradeProbe ?? throw new ArgumentNullException(nameof(upgradeProbe));
    private readonly ILogger<ManualGatewayProbe> logger = logger ?? throw new ArgumentNullException(nameof(logger));

    public async Task<ManualGatewayProbeResult> ProbeAsync(string? externalGatewayUrl, CancellationToken cancellationToken)
    {
        var verdict = ExternalGatewayUrlValidation.Validate(externalGatewayUrl);
        if (!verdict.Ok)
        {
            return Result(false, false, verdict, verdict.FirstError);
        }

        var wsUri = ToWebSocketUri(verdict.NormalizedUrl!);
        GatewayUpgradeOutcome upgrade;
        try
        {
            upgrade = await upgradeProbe.TryUpgradeAsync(wsUri, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Manual gateway upgrade probe faulted; reporting the gateway not reachable.");
            return Result(false, false, verdict, ex.Message);
        }

        return Result(upgrade.Reachable, upgrade.UpgradeSupported, verdict, upgrade.Detail);
    }

    private static ManualGatewayProbeResult Result(bool reachable, bool? upgrade, ExternalGatewayUrlVerdict verdict, string? message)
        => new()
        {
            GatewayReachable = reachable,
            WebSocketUpgradeSupported = upgrade,
            Warnings = verdict.Warnings,
            Message = message,
        };

    internal static Uri ToWebSocketUri(string normalizedUrl)
    {
        var uri = new Uri(normalizedUrl, UriKind.Absolute);
        var scheme = uri.Scheme.ToLowerInvariant() switch
        {
            "https" => "wss",
            "http" => "ws",
            var other => other,
        };

        if (string.Equals(scheme, uri.Scheme, StringComparison.OrdinalIgnoreCase))
        {
            return uri;
        }

        var builder = new UriBuilder(uri) { Scheme = scheme };
        if (uri.IsDefaultPort)
        {
            builder.Port = -1;
        }

        return builder.Uri;
    }
}
