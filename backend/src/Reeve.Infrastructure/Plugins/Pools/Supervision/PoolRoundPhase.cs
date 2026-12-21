namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

internal abstract record PoolRoundPhase
{
    private PoolRoundPhase()
    {
    }

    public sealed record Idle : PoolRoundPhase;

    public sealed record Running : PoolRoundPhase;

    public sealed record RunningWithAnotherPending : PoolRoundPhase;

    public (PoolRoundPhase Next, bool StartNow) Requested() => this switch
    {
        Idle => (new Running(), true),
        Running or RunningWithAnotherPending => (new RunningWithAnotherPending(), false),
        _ => throw new InvalidOperationException($"The round phase {GetType().Name} is not a known case."),
    };

    public (PoolRoundPhase Next, bool RunAgain) Finished() => this switch
    {
        Running => (new Idle(), false),
        RunningWithAnotherPending => (new Running(), true),
        Idle => throw new InvalidOperationException("A round finished while none was running."),
        _ => throw new InvalidOperationException($"The round phase {GetType().Name} is not a known case."),
    };
}
