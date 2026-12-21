namespace Reeve.PluginHost.Supervision;

internal abstract record SweepPhase
{
    private SweepPhase()
    {
    }

    public sealed record Idle : SweepPhase;

    public sealed record Sweeping : SweepPhase;

    public sealed record SweepingWithAnotherPending : SweepPhase;

    public (SweepPhase Next, bool StartNow) Requested() => this switch
    {
        Idle => (new Sweeping(), true),
        Sweeping or SweepingWithAnotherPending => (new SweepingWithAnotherPending(), false),
        _ => throw new InvalidOperationException($"The sweep phase {GetType().Name} is not a known case."),
    };

    public (SweepPhase Next, bool SweepAgain) Finished() => this switch
    {
        Sweeping => (new Idle(), false),
        SweepingWithAnotherPending => (new Sweeping(), true),
        Idle => throw new InvalidOperationException("A sweep finished while none was running."),
        _ => throw new InvalidOperationException($"The sweep phase {GetType().Name} is not a known case."),
    };
}
