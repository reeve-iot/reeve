using Reeve.Domain.Entities;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Plugins;

public interface IWorkflowHttpCallRecorder : IWorkflowRunLogContributor
{
    void Append(RecordedHttpCall call);
}

public sealed record RecordedHttpCall(string NodeId, string BlockTypeId, string Message, string DataJson, LogEntryLevel Level);

public sealed class WorkflowHttpCallRecorder : IWorkflowHttpCallRecorder
{
    private readonly System.Threading.Lock _gate = new();
    private readonly List<RecordedHttpCall> _calls = new();

    public void Append(RecordedHttpCall call) { lock (_gate) _calls.Add(call); }

    public IReadOnlyList<WorkflowExecutionLogEntry> DrainEntries(Guid executionId)
    {
        RecordedHttpCall[] snapshot;
        lock (_gate)
        {
            if (_calls.Count == 0) return Array.Empty<WorkflowExecutionLogEntry>();
            snapshot = _calls.ToArray();
            _calls.Clear();
        }
        var now = DateTimeOffset.UtcNow;
        var entries = new WorkflowExecutionLogEntry[snapshot.Length];
        for (var i = 0; i < snapshot.Length; i++)
        {
            var c = snapshot[i];
            entries[i] = new WorkflowExecutionLogEntry(Guid.NewGuid(), executionId, c.NodeId, c.BlockTypeId,
                c.Level, c.Message, c.DataJson, iterationIndex: null, callStackJson: null, now);
        }
        return entries;
    }
}
