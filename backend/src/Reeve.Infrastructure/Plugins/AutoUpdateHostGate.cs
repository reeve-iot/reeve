using System.Text.Json;
using Reeve.Application.Versioning;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Plugins;

internal sealed record AutoUpdateHostPick(string? Candidate, string? HeldVersion, (string Reason, string Detail, bool UpgradeHostCures)? HeldBy)
{
    public static AutoUpdateHostPick Nothing { get; } = new(null, null, null);
}

internal static class AutoUpdateHostGate
{
    public static AutoUpdateHostPick Pick(
        PluginAutoUpdateMode mode,
        string baseline,
        IReadOnlyCollection<PluginRepositoryRelease> releases,
        string pluginTypeId,
        IHostRuntimeVersion hostRuntime)
    {
        var permitted = releases
            .Where(r => AutoUpdateMatcher.Permits(mode, baseline, r.Version) && !PluginRepositoryService.IsUndeclaredNative(r.ManifestJson))
            .ToList();
        var newest = AutoUpdateMatcher.PickBestCandidate(mode, baseline, permitted.Select(r => r.Version));
        if (newest is null)
            return AutoUpdateHostPick.Nothing;

        (string Reason, string Detail, bool UpgradeHostCures)? Refusal(PluginRepositoryRelease release) => PluginRepositoryService.HostRefusal(
            release.ManifestJson, pluginTypeId, release.Version, hostRuntime, unattended: true);

        var newestRefusal = Refusal(permitted.First(r => string.Equals(r.Version, newest, StringComparison.Ordinal)));
        if (newestRefusal is null)
            return new AutoUpdateHostPick(newest, null, null);

        var candidate = AutoUpdateMatcher.PickBestCandidate(
            mode, baseline, permitted.Where(r => Refusal(r) is null).Select(r => r.Version));
        return new AutoUpdateHostPick(candidate, newest, newestRefusal);
    }

    public static string HoldAnomaliesJson(string reason, bool upgradeHostCures) => JsonSerializer.Serialize(new[]
    {
        new
        {
            Code = reason,
            Severity = PluginAnomalySeverity.Critical,
            Previous = (string?)null,
            Candidate = (string?)null,
            UpgradeHostCures = upgradeHostCures,
        },
    });

    public static bool IsHostHold(PluginAutoUpdateSubscription sub)
    {
        if (sub.PendingApprovalVersion is null || string.IsNullOrWhiteSpace(sub.PendingApprovalAnomaliesJson))
            return false;
        try
        {
            using var document = JsonDocument.Parse(sub.PendingApprovalAnomaliesJson);
            if (document.RootElement.ValueKind != JsonValueKind.Array || document.RootElement.GetArrayLength() == 0)
                return false;
            return document.RootElement.EnumerateArray().All(anomaly =>
                anomaly.ValueKind == JsonValueKind.Object
                && anomaly.TryGetProperty("Code", out var code)
                && code.ValueKind == JsonValueKind.String
                && anomaly.TryGetProperty("UpgradeHostCures", out var cures)
                && cures.ValueKind == JsonValueKind.True);
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
