using Reeve.Workloads.Abstractions.Providers;

namespace Reeve.Infrastructure.Workloads.HostBootstrap;

public static class ManualGatewayPreflightChecks
{
    public const string UrlCheckId = "external-gateway-url";
    public const string TlsCheckId = "external-gateway-url-tls";

    public static IReadOnlyList<PreflightCheck> For(string? externalGatewayUrl)
    {
        var verdict = ExternalGatewayUrlValidation.Validate(externalGatewayUrl);
        var checks = new List<PreflightCheck>();

        if (verdict.Errors.Count > 0)
        {
            checks.AddRange(verdict.Errors.Select(error => PreflightCheck.Fail(
                UrlCheckId,
                PreflightSeverity.Error,
                error,
                "Set an externally-reachable gateway URL in Workloads settings → manual.externalGatewayUrl " +
                "(typically the same https:// origin the Reeve UI/API already use).")));
        }
        else
        {
            checks.Add(PreflightCheck.Pass(
                UrlCheckId,
                $"External gateway URL '{verdict.NormalizedUrl}' is valid and externally addressable."));
        }

        checks.AddRange(verdict.Warnings.Select(warning => PreflightCheck.Fail(
            TlsCheckId,
            PreflightSeverity.Warning,
            warning,
            "Use a 'wss://' / 'https://' URL for a real deployment.")));

        return checks;
    }
}
