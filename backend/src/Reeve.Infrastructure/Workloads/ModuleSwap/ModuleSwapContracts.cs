using System.Text.Json.Serialization;
using Reeve.Infrastructure.Plugins.Runtime;

namespace Reeve.Infrastructure.Workloads.ModuleSwap;

public interface IModuleSwapCoordinator
{
    Task CommitAsync(string sourceKey, string pluginTypeId, string targetVersion, CancellationToken cancellationToken);

    ReplicaTypeReport? ReadReport(string replicaId, string pluginTypeId, Guid censusIncarnation);

    void RetainReports(IReadOnlyCollection<string> liveReplicaIds, TimeSpan liveness);

    Task RequestFleetReAnnounceAsync(CancellationToken cancellationToken);
}

public interface IModuleSwapReporter
{
    Task AnnounceAllLoadedAsync(CancellationToken cancellationToken = default);

    void FoldPublishesInto(Func<ModuleSwapAck, CancellationToken, Task> fold);
}

public sealed record ModuleSwapOccurrence(
    [property: JsonPropertyName("instanceId")] Guid? InstanceId,
    [property: JsonPropertyName("version")] string? Version,
    [property: JsonPropertyName("count")] int Count,
    [property: JsonPropertyName("reason")] string Reason,
    [property: JsonPropertyName("atUtc")] DateTimeOffset AtUtc,
    [property: JsonPropertyName("firstSequence")] long FirstSequence,
    [property: JsonPropertyName("latestSequence")] long LatestSequence);

public sealed record ModuleSwapBlocks(
    [property: JsonPropertyName("version")] string? Version,
    [property: JsonPropertyName("result")] string Result,
    [property: JsonPropertyName("reason")] string? Reason,
    [property: JsonPropertyName("refused")] IReadOnlyList<string>? Refused)
{
    public static ModuleSwapBlocks Of(BlockSwapOutcome outcome) =>
        new(outcome.Version, char.ToLowerInvariant(outcome.Result.ToString()[0]) + outcome.Result.ToString()[1..], outcome.Reason,
            outcome.Refused);

    public BlockSwapOutcome? ToOutcome() =>
        Enum.TryParse<PartSwapResult>(Result, ignoreCase: true, out var result) && Enum.IsDefined(result)
            ? new BlockSwapOutcome(Version, result, Reason) { Refused = Refused ?? [] }
            : null;
}

public sealed record ModuleSwapAlertSubscribers(
    [property: JsonPropertyName("version")] string? Version,
    [property: JsonPropertyName("result")] string Result,
    [property: JsonPropertyName("reason")] string? Reason)
{
    public static ModuleSwapAlertSubscribers Of(AlertSubscriberSwapOutcome outcome) =>
        new(outcome.Version, char.ToLowerInvariant(outcome.Result.ToString()[0]) + outcome.Result.ToString()[1..], outcome.Reason);

    public AlertSubscriberSwapOutcome? ToOutcome() =>
        Enum.TryParse<PartSwapResult>(Result, ignoreCase: true, out var result) && Enum.IsDefined(result)
            ? new AlertSubscriberSwapOutcome(Version, result, Reason)
            : null;
}

public sealed record ModuleSwapRetirement(
    [property: JsonPropertyName("result")] string Result,
    [property: JsonPropertyName("runCount")] int RunCount,
    [property: JsonPropertyName("reason")] string? Reason)
{
    [JsonPropertyName("blockTypeIds")]
    public IReadOnlyList<string>? BlockTypeIds { get; init; }

    public static ModuleSwapRetirement Of(BlockRetirementOutcome outcome) =>
        new(char.ToLowerInvariant(outcome.Result.ToString()[0]) + outcome.Result.ToString()[1..], outcome.Runs.Count, outcome.Reason)
        {
            BlockTypeIds = [.. outcome.BlockTypeIds.Order(StringComparer.Ordinal)],
        };

    public BlockRetirementReport? ToReport() =>
        Enum.TryParse<BlockRetirementResult>(Result, ignoreCase: true, out var result) && Enum.IsDefined(result)
            ? new BlockRetirementReport(result, RunCount, Reason) { BlockTypeIds = BlockTypeIds ?? [] }
            : null;
}

public sealed record ModuleSwapAck(
    [property: JsonPropertyName("replicaId")] string ReplicaId,
    [property: JsonPropertyName("pluginTypeId")] string ModuleId,
    [property: JsonPropertyName("loadedVersion")] string LoadedVersion,
    [property: JsonPropertyName("atUtc")] DateTimeOffset AtUtc)
{
    public const string AnnounceNudgePluginType = "*";

    public const string Sentinel = "~not-at-a-version";

    [JsonPropertyName("isAnnounceNudge")]
    public bool IsAnnounceNudge => string.IsNullOrWhiteSpace(LoadedVersion);

    [JsonPropertyName("state")]
    public string? State { get; init; }

    [JsonPropertyName("safeMode")]
    public string? SafeMode { get; init; }

    [JsonPropertyName("occurrences")]
    public IReadOnlyList<ModuleSwapOccurrence>? Occurrences { get; init; }

    [JsonPropertyName("incarnation")]
    public Guid? Incarnation { get; init; }

    [JsonPropertyName("sequence")]
    public long? Sequence { get; init; }

    [JsonPropertyName("blocks")]
    public ModuleSwapBlocks? Blocks { get; init; }

    [JsonPropertyName("alertSubscribers")]
    public ModuleSwapAlertSubscribers? AlertSubscribers { get; init; }

    [JsonPropertyName("retirement")]
    public ModuleSwapRetirement? Retirement { get; init; }

    public ReplicaTypeReport? ToReport()
    {
        if (IsAnnounceNudge || Incarnation is not { } incarnation || Sequence is not { } sequence
            || !Enum.TryParse<ReplicaTypeState>(State, ignoreCase: true, out var state)
            || !Enum.TryParse<SafeModeCause>(SafeMode, ignoreCase: true, out var safeMode))
        {
            return null;
        }

        var occurrences = (Occurrences ?? []).Select(o => new FaultOccurrences(
            new OccurrenceKey(
                ReplicaId,
                incarnation,
                o.InstanceId is { } instanceId ? new FaultSubject.Instance(instanceId) : new FaultSubject.Registration(ModuleId),
                o.Version),
            ModuleId, o.FirstSequence, o.LatestSequence, o.Count, o.Reason, o.AtUtc)).ToList();
        return new ReplicaTypeReport(
            ReplicaId, ModuleId, incarnation, sequence, state,
            string.Equals(LoadedVersion, Sentinel, StringComparison.Ordinal) ? null : LoadedVersion,
            safeMode, occurrences)
        {
            Blocks = Blocks?.ToOutcome(),
            AlertSubscribers = AlertSubscribers?.ToOutcome(),
            Retirement = Retirement?.ToReport(),
        };
    }
}
