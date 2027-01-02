namespace Reeve.Infrastructure.BusinessEvents;

internal enum WorkState
{
    Idle,
    Working,
    Owed,
    Stopped,
}

internal enum WorkSignal
{
    Asked,
    Done,
    Stop,
}

internal readonly record struct WorkStep(WorkState State, bool Start);

internal sealed class WorkCycle
{
    private readonly Lock gate = new();
    private WorkState state = WorkState.Idle;

    public static WorkStep Next(WorkState state, WorkSignal signal) => (state, signal) switch
    {
        (WorkState.Stopped, _) or (_, WorkSignal.Stop) => new(WorkState.Stopped, false),
        (WorkState.Idle, WorkSignal.Asked) => new(WorkState.Working, true),
        (WorkState.Working or WorkState.Owed, WorkSignal.Asked) => new(WorkState.Owed, false),
        (WorkState.Working, WorkSignal.Done) => new(WorkState.Idle, false),
        (WorkState.Owed, WorkSignal.Done) => new(WorkState.Working, true),
        _ => throw new InvalidOperationException($"Work in the state {state} cannot take the signal {signal}."),
    };

    public bool Ask() => Take(WorkSignal.Asked);

    public bool Done() => Take(WorkSignal.Done);

    public void Stop() => Take(WorkSignal.Stop);

    private bool Take(WorkSignal signal)
    {
        lock (gate)
        {
            (state, var start) = Next(state, signal);
            return start;
        }
    }
}
