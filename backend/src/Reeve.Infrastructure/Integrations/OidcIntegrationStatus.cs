using Reeve.Application.Configuration;
using Reeve.Contracts;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Integrations;

internal static class OidcIntegrationStatus
{
    public static IntegrationHealthStatus For(bool configured) =>
        configured ? IntegrationHealthStatus.ConfiguredNotChecked : IntegrationHealthStatus.NotConfigured;

    public static string MessageOf(IntegrationHealthStatus status) =>
        status == IntegrationHealthStatus.NotConfigured ? "Not configured" : "Configured; the provider has not been contacted.";

    public static IntegrationSummaryResponse Reported(IntegrationSummaryResponse stored, OidcConfig? managed)
    {
        var storedStatus = Enum.Parse<IntegrationHealthStatus>(stored.HealthStatus);
        var status = managed is not null
            ? For(managed.Enabled && managed.Providers.Count > 0)
            : storedStatus == IntegrationHealthStatus.Healthy ? IntegrationHealthStatus.ConfiguredNotChecked : storedStatus;
        return stored with
        {
            HealthStatus = status.ToString(),
            Message = managed is null && status == storedStatus ? stored.Message : MessageOf(status),
            LastSuccessfulCheckAtUtc = null,
        };
    }
}
