namespace Reeve.Domain.Alerts;

public static class PluginIssueAlerts
{
    public const string SecretUnreadableCode = "secret_unreadable";

    public const string WorkloadConsentUncheckedCode = "workload.consent_unchecked";

    private const string WorkloadPrefix = "workload.";
    private const string RollIncompleteSuffix = ".module_swap_incomplete";
    private const string UnavailableSuffix = ".unavailable";
    private const string CrashLoopSuffix = ".crashloop";
    private static readonly string[] OutageDetailSuffixes = [".stuck", CrashLoopSuffix];
    private static readonly string[] DiagnosticSuffixes = [.. OutageDetailSuffixes, ".version_skew", ".parked", UnavailableSuffix];
    private const string RollbackFailedSuffix = ".rollback_failed";

    public static string WorkloadUnavailableCode(string workloadId) => WorkloadPrefix + workloadId + UnavailableSuffix;

    public static string? WorkloadOfUnavailableCode(string code) => WorkloadBetween(code, [UnavailableSuffix]);

    public static string? OutageCodeFolding(string code) =>
        WorkloadBetween(code, OutageDetailSuffixes) is { } workload ? WorkloadUnavailableCode(workload) : null;

    public static bool IsCrashLoopCode(string code) => WorkloadBetween(code, [CrashLoopSuffix]) is not null;

    public static IReadOnlyList<string> CodesFoldedInto(string code) =>
        WorkloadOfUnavailableCode(code) is { } workload ? [.. OutageDetailSuffixes.Select(suffix => WorkloadPrefix + workload + suffix)] : [];

    public static bool IsCoreMappedCode(string code) => CoreKindFor(code) is not null;

    public static AlertFingerprint FingerprintOf(Guid pluginInstanceId, string code, string? subject = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        var instance = pluginInstanceId.ToString("D");
        var coreKind = CoreKindFor(code);
        if (coreKind is not null && subject is not null)
            throw new ArgumentException("A subject is not part of core-mapped issue fingerprints.", nameof(subject));
        if (coreKind == "plugin.secret_unreadable")
            return Create("plugin.secret_unreadable", new() { ["pluginInstanceId"] = instance });
        if (coreKind == "plugin.roll_incomplete")
        {
            var workload = WorkloadBetween(code, [RollIncompleteSuffix])!;
            return Create("plugin.roll_incomplete", new() { ["pluginInstanceId"] = instance, ["workload"] = workload });
        }
        if (coreKind is "workload.diagnostic" or "workload.rollback_failed")
            return Create(coreKind, new() { ["pluginInstanceId"] = instance, ["code"] = code });
        return Create("plugin.issue", new() { ["pluginInstanceId"] = instance, ["code"] = code, ["subject"] = subject });
    }

    private static string? CoreKindFor(string code)
    {
        if (string.Equals(code, SecretUnreadableCode, StringComparison.Ordinal)) return "plugin.secret_unreadable";
        if (string.Equals(code, WorkloadConsentUncheckedCode, StringComparison.Ordinal)) return "workload.diagnostic";
        if (WorkloadBetween(code, [RollIncompleteSuffix]) is not null) return "plugin.roll_incomplete";
        if (WorkloadBetween(code, [RollbackFailedSuffix]) is not null) return "workload.rollback_failed";
        return WorkloadBetween(code, DiagnosticSuffixes) is not null ? "workload.diagnostic" : null;
    }

    public static bool IsRollIncompleteCode(string code) => WorkloadBetween(code, [RollIncompleteSuffix]) is not null;

    public static string? WorkloadOfRollCode(string code) => WorkloadBetween(code, [RollIncompleteSuffix]);

    private static string? WorkloadBetween(string code, string[] suffixes)
    {
        if (!code.StartsWith(WorkloadPrefix, StringComparison.Ordinal)) return null;
        foreach (var suffix in suffixes)
        {
            if (!code.EndsWith(suffix, StringComparison.Ordinal) || code.Length < WorkloadPrefix.Length + suffix.Length) continue;
            var workload = code[WorkloadPrefix.Length..^suffix.Length];
            return string.IsNullOrWhiteSpace(workload) ? null : workload;
        }

        return null;
    }

    private static AlertFingerprint Create(string kind, Dictionary<string, string?> parameters) =>
        AlertFingerprint.Create(AlertKindCatalog.All[kind], parameters);
}
