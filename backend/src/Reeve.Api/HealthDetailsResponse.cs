using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Reeve.Api;

internal sealed record HealthDetailsResponse(
    string Status,
    TimeSpan Duration,
    int? UnresolvedSecretReferenceCount,
    DateTimeOffset? UnresolvedSecretReferencesAsOf,
    IEnumerable<HealthDetailsCheck> Checks)
{
    public static object ForCaller(
        HealthReport report,
        bool mayViewDetail,
        int? unresolvedSecretReferenceCount,
        DateTimeOffset? unresolvedSecretReferencesAsOf) => mayViewDetail
            ? From(report, unresolvedSecretReferenceCount, unresolvedSecretReferencesAsOf)
            : HealthStatusResponse.From(report);

    public static HealthDetailsResponse From(
        HealthReport report,
        int? unresolvedSecretReferenceCount,
        DateTimeOffset? unresolvedSecretReferencesAsOf) => new(
            report.Status.ToString(), report.TotalDuration,
            unresolvedSecretReferenceCount, unresolvedSecretReferencesAsOf,
            report.Entries.Select(entry => new HealthDetailsCheck(
                entry.Key, entry.Value.Status.ToString(), entry.Value.Description, entry.Value.Duration)));
}

internal sealed record HealthDetailsCheck(string Name, string Status, string? Description, TimeSpan Duration);

internal sealed record HealthStatusResponse(string Status, IEnumerable<HealthStatusCheck> Checks)
{
    public static HealthStatusResponse From(HealthReport report) => new(
        report.Status.ToString(),
        report.Entries.Select(entry => new HealthStatusCheck(entry.Key, entry.Value.Status.ToString())));
}

internal sealed record HealthStatusCheck(string Name, string Status);
