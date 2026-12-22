namespace Reeve.Infrastructure.Plugins.Runtime;

public sealed record AlertSubscriberSwapOutcome(string? Version, PartSwapResult Result, string? Reason)
{
    public bool Swapped => Result == PartSwapResult.Swapped;

    public static AlertSubscriberSwapOutcome Live(string? version) => new(version, PartSwapResult.Swapped, null);

    public static AlertSubscriberSwapOutcome NotSwapped(string? version, string reason) =>
        new(version, PartSwapResult.NotSwapped, reason);

    public string Describe() => Result switch
    {
        PartSwapResult.Swapped => "alert subscribers swapped live",
        _ => $"alert subscribers not swapped: {Reason}",
    };
}
