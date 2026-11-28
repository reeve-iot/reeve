using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Reeve.Api;

internal sealed record HealthDetailsResponse(
    string Status,
    TimeSpan Duration,
    bool SafeMode,
    string? SafeModeReason,
    int? UnresolvedSecretReferenceCount,
    DateTimeOffset? UnresolvedSecretReferencesAsOf,
    IEnumerable<HealthDetailsCheck> Checks)
{
    public static object ForCaller(
        HealthReport report,
        bool mayViewDetail,
        bool safeMode,
        string? safeModeReason,
        int? unresolvedSecretReferenceCount,
        DateTimeOffset? unresolvedSecretReferencesAsOf) => mayViewDetail
            ? From(report, safeMode, safeModeReason, unresolvedSecretReferenceCount, unresolvedSecretReferencesAsOf)
            : HealthStatusResponse.From(report, safeMode);

    public static HealthDetailsResponse From(
        HealthReport report,
        bool safeMode,
        string? safeModeReason,
        int? unresolvedSecretReferenceCount,
        DateTimeOffset? unresolvedSecretReferencesAsOf) => new(
            report.Status.ToString(), report.TotalDuration, safeMode, safeModeReason,
            unresolvedSecretReferenceCount, unresolvedSecretReferencesAsOf,
            report.Entries.Select(entry => new HealthDetailsCheck(
                entry.Key, entry.Value.Status.ToString(), entry.Value.Description, entry.Value.Duration)));
}

internal sealed record HealthDetailsCheck(string Name, string Status, string? Description, TimeSpan Duration);

internal sealed record HealthStatusResponse(string Status, bool SafeMode, IEnumerable<HealthStatusCheck> Checks)
{
    public static HealthStatusResponse From(HealthReport report, bool safeMode) => new(
        report.Status.ToString(), safeMode,
        report.Entries.Select(entry => new HealthStatusCheck(entry.Key, entry.Value.Status.ToString())));
}

internal sealed record HealthStatusCheck(string Name, string Status);
