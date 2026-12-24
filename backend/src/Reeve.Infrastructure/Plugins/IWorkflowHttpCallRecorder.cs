using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Plugins;

public interface IWorkflowHttpCallRecorder
{
    void Append(RecordedHttpCall call);

    IReadOnlyList<RecordedHttpCall> Drain();
}

public sealed record RecordedHttpCall(string NodeId, string BlockTypeId, string Message, string DataJson, LogEntryLevel Level)
{
    public DateTimeOffset RecordedAt { get; init; }
}

public sealed class WorkflowHttpCallRecorder(TimeProvider clock) : IWorkflowHttpCallRecorder
{
    private readonly System.Threading.Lock _gate = new();
    private readonly List<RecordedHttpCall> _calls = new();

    public void Append(RecordedHttpCall call)
    {
        lock (_gate) _calls.Add(call with { RecordedAt = clock.GetUtcNow() });
    }

    public IReadOnlyList<RecordedHttpCall> Drain()
    {
        lock (_gate)
        {
            RecordedHttpCall[] drained = [.. _calls];
            _calls.Clear();
            return drained;
        }
    }
}
