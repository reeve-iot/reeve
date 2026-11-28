using Reeve.Application.Workflows;

namespace Reeve.Infrastructure.Plugins.Runtime;

public enum BlockRetirementResult
{
    Waiting,
    Removed,
    Kept,
    Ended,
}

public sealed record BlockRetirementOutcome(BlockRetirementResult Result, IReadOnlyList<LiveBlockRun> Runs, string? Reason = null)
{
    public IReadOnlyCollection<string> BlockTypeIds { get; init; } = [];

    public static BlockRetirementOutcome Waiting { get; } = new(BlockRetirementResult.Waiting, []);

    public static BlockRetirementOutcome Removed { get; } = new(BlockRetirementResult.Removed, []);

    public static BlockRetirementOutcome Kept(IReadOnlyList<LiveBlockRun> runs, string? reason = null) =>
        new(BlockRetirementResult.Kept, runs, reason);

    public static BlockRetirementOutcome Ended(string reason) => new(BlockRetirementResult.Ended, [], reason);

    public bool Equals(BlockRetirementOutcome? other) =>
        other is not null
        && Result == other.Result
        && string.Equals(Reason, other.Reason, StringComparison.Ordinal)
        && Runs.SequenceEqual(other.Runs);

    public override int GetHashCode() => HashCode.Combine(Result, Reason, Runs.Count);

    public string Describe() => Result switch
    {
        BlockRetirementResult.Waiting => "blocks retiring: waiting for the live runs that use them",
        BlockRetirementResult.Removed => "blocks removed",
        BlockRetirementResult.Kept when Reason is not null => $"blocks kept until restart: {Reason}",
        BlockRetirementResult.Kept => $"blocks kept until restart: {Runs.Count} live run(s) still use them",
        _ => $"block retirement ended: {Reason}",
    };
}
