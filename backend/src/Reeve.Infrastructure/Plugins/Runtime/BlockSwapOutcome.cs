namespace Reeve.Infrastructure.Plugins.Runtime;

public enum PartSwapResult
{
    Swapped,
    AfterRestart,
    NotSwapped,
}

public sealed record BlockSwapOutcome(string? Version, PartSwapResult Result, string? Reason)
{
    public IReadOnlyList<string> Refused { get; init; } = [];

    public bool Swapped => Result == PartSwapResult.Swapped;

    public static BlockSwapOutcome Live(string? version, IReadOnlyCollection<string>? refused = null) =>
        new(version, PartSwapResult.Swapped, null)
        {
            Refused = refused is { Count: > 0 } ? [.. refused.Order(StringComparer.OrdinalIgnoreCase)] : [],
        };

    public static BlockSwapOutcome AfterRestart(string? version, string reason) => new(version, PartSwapResult.AfterRestart, reason);

    public static BlockSwapOutcome NotSwapped(string? version, string reason) => new(version, PartSwapResult.NotSwapped, reason);

    public bool Equals(BlockSwapOutcome? other) =>
        other is not null
        && Result == other.Result
        && string.Equals(Version, other.Version, StringComparison.Ordinal)
        && string.Equals(Reason, other.Reason, StringComparison.Ordinal)
        && Refused.SequenceEqual(other.Refused, StringComparer.Ordinal);

    public override int GetHashCode() => HashCode.Combine(Version, Result, Reason, Refused.Count);

    public string Describe() => Result switch
    {
        PartSwapResult.Swapped when Refused.Count > 0 =>
            $"blocks swapped live, except {string.Join(", ", Refused.Select(id => $"`{id}`"))}, which the block registry refused; the replica log names why",
        PartSwapResult.Swapped => "blocks swapped live",
        PartSwapResult.AfterRestart => $"blocks after restart: {Reason}",
        _ => $"blocks not swapped: {Reason}",
    };
}
