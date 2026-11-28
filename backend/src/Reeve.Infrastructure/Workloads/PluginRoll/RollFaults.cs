using System.Text.Json;
using Reeve.Infrastructure.Plugins.Runtime;

namespace Reeve.Infrastructure.Workloads.PluginRoll;

public sealed record RollFaultEntry(long LatestSequence, int Count, string Reason, string ReplicaId);

public static class RollFaultKey
{
    public static string Of(OccurrenceKey key) =>
        Encode(key.ReplicaId, key.Incarnation, Subject(key.Subject), key.Version);

    public static string SafeMode(string replicaId, Guid incarnation, string targetVersion) =>
        Encode(replicaId, incarnation, "safe-mode", targetVersion);

    private static string Subject(FaultSubject subject) => subject switch
    {
        FaultSubject.Instance instance => $"instance:{instance.InstanceId:D}",
        FaultSubject.Registration registration => $"registration:{registration.PluginTypeId.Trim().ToLowerInvariant()}",
        _ => throw new ArgumentOutOfRangeException(nameof(subject), subject, "unknown fault subject"),
    };

    private static string Encode(string replicaId, Guid incarnation, string subject, string? version) =>
        JsonSerializer.Serialize(new[] { replicaId, incarnation.ToString("N"), subject, version });
}

public sealed record RollFaultWrite(
    IReadOnlyDictionary<string, RollFaultEntry> Faults, bool AddsKey, string? FirstNewReason, string? FirstNewReplicaId);

public static class RollFaults
{
    private const int ReasonLimit = 500;
    private const string SafeModeReason = "in safe mode after boot failures";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static bool IsUnacknowledged(string key, long latestSequence, IReadOnlyDictionary<string, long> acknowledged) =>
        !acknowledged.TryGetValue(key, out var seen) || latestSequence > seen;

    public static IReadOnlyDictionary<string, RollFaultEntry> Unacknowledged(
        string targetVersion,
        IReadOnlyList<ReplicaTypeReport> censusReports,
        TypeRuntimeState ownState,
        string ownReplicaId,
        Guid ownIncarnation,
        IReadOnlyDictionary<string, long> acknowledged)
    {
        var seen = new Dictionary<string, RollFaultEntry>(StringComparer.Ordinal);
        foreach (var report in censusReports)
        {
            Collect(seen, targetVersion, report.Occurrences, report.SafeMode, report.ReplicaId, report.Incarnation);
        }

        Collect(seen, targetVersion, ownState.Occurrences, ownState.SafeMode, ownReplicaId, ownIncarnation);
        return seen
            .Where(f => IsUnacknowledged(f.Key, f.Value.LatestSequence, acknowledged))
            .ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal);
    }

    public static RollFaultWrite? Plan(
        IReadOnlyDictionary<string, RollFaultEntry> unacknowledged, IReadOnlyDictionary<string, RollFaultEntry>? listed)
    {
        var faults = new Dictionary<string, RollFaultEntry>(
            listed ?? new Dictionary<string, RollFaultEntry>(), StringComparer.Ordinal);
        RollFaultEntry? firstNew = null;
        var changed = false;
        foreach (var (key, entry) in unacknowledged.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            if (!faults.TryGetValue(key, out var kept))
            {
                firstNew ??= entry;
                faults[key] = entry;
                changed = true;
            }
            else if (entry.LatestSequence > kept.LatestSequence)
            {
                faults[key] = entry;
                changed = true;
            }
        }

        return changed ? new RollFaultWrite(faults, firstNew is not null, firstNew?.Reason, firstNew?.ReplicaId) : null;
    }

    public static string EncodeFaults(IReadOnlyDictionary<string, RollFaultEntry> faults) =>
        JsonSerializer.Serialize(
            faults.OrderBy(f => f.Key, StringComparer.Ordinal).ToDictionary(
                f => f.Key,
                f => new StoredFault
                {
                    LatestSequence = f.Value.LatestSequence,
                    Count = f.Value.Count,
                    Reason = f.Value.Reason,
                    ReplicaId = f.Value.ReplicaId,
                }),
            Json);

    public static IReadOnlyDictionary<string, RollFaultEntry> DecodeFaults(string? json)
    {
        if (json is null)
        {
            return new Dictionary<string, RollFaultEntry>(StringComparer.Ordinal);
        }

        var stored = JsonSerializer.Deserialize<Dictionary<string, StoredFault>>(json, Json)
            ?? throw new JsonException("the fault list is null");
        return stored.ToDictionary(
            f => f.Key, f => new RollFaultEntry(f.Value.LatestSequence, f.Value.Count, f.Value.Reason, f.Value.ReplicaId),
            StringComparer.Ordinal);
    }

    public static IReadOnlyDictionary<string, long> DecodeAcknowledged(string json) =>
        new Dictionary<string, long>(
            JsonSerializer.Deserialize<Dictionary<string, long>>(json, Json) ?? throw new JsonException("the set is null"),
            StringComparer.Ordinal);

    private static void Collect(
        Dictionary<string, RollFaultEntry> seen, string targetVersion, IEnumerable<FaultOccurrences> occurrences,
        SafeModeCause safeMode, string replicaId, Guid incarnation)
    {
        foreach (var occurrence in occurrences)
        {
            if (string.Equals(occurrence.Key.Version, targetVersion, StringComparison.Ordinal))
            {
                Keep(seen, RollFaultKey.Of(occurrence.Key), new RollFaultEntry(
                    occurrence.LatestSequence, occurrence.Count, Truncate(occurrence.LatestReason), occurrence.Key.ReplicaId));
            }
        }

        if (safeMode == SafeModeCause.AutoAfterBootFailures)
        {
            Keep(seen, RollFaultKey.SafeMode(replicaId, incarnation, targetVersion), new RollFaultEntry(0, 1, SafeModeReason, replicaId));
        }
    }

    private static void Keep(Dictionary<string, RollFaultEntry> seen, string key, RollFaultEntry entry)
    {
        if (!seen.TryGetValue(key, out var kept) || entry.LatestSequence > kept.LatestSequence)
        {
            seen[key] = entry;
        }
    }

    private static string Truncate(string reason) => reason.Length <= ReasonLimit ? reason : reason[..ReasonLimit];

    private sealed class StoredFault
    {
        public required long LatestSequence { get; init; }

        public int Count { get; init; }

        public string Reason { get; init; } = "";

        public string ReplicaId { get; init; } = "";
    }
}
