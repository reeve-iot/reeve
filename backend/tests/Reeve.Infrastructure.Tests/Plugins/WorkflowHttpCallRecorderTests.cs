using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Xunit;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class WorkflowHttpCallRecorderTests
{
    [Fact]
    public void Sink_records_into_recorder_as_node_attributed_log_entry_with_summary()
    {
        var executionId = Guid.NewGuid();
        var recorder = new WorkflowHttpCallRecorder();
        var sink = new WorkflowHttpCallSink(recorder, nodeId: "node-1", blockTypeId: "HttpRequest", openAlerts: new Reeve.Infrastructure.Security.OpenEgressAlerts());
        sink.Record(new HttpCallRecord("GET", "api.example.com", "/v1/x", StatusCode: 200, DurationMs: 42, Error: null));

        var entry = recorder.DrainEntries(executionId).Should().ContainSingle().Subject;
        entry.ExecutionLogId.Should().Be(executionId);
        entry.NodeId.Should().Be("node-1");
        entry.BlockTypeId.Should().Be("HttpRequest");
        entry.Level.Should().Be(LogEntryLevel.Info);
        entry.Message.Should().Contain("GET").And.Contain("api.example.com").And.Contain("/v1/x").And.Contain("200");
        entry.DataJson!.Should().Contain("\"host\":\"api.example.com\"").And.Contain("\"status\":200").And.Contain("\"durationMs\":42");
    }

    [Fact]
    public void Faulted_call_is_recorded_as_warning()
    {
        var recorder = new WorkflowHttpCallRecorder();
        new WorkflowHttpCallSink(recorder, "node-1", "HttpRequest", new Reeve.Infrastructure.Security.OpenEgressAlerts())
            .Record(new HttpCallRecord("GET", "down.example.com", "/p", null, 5, "HttpRequestException"));
        var e = recorder.DrainEntries(Guid.NewGuid())[0];
        e.Level.Should().Be(LogEntryLevel.Warning);
        e.DataJson!.Should().Contain("\"status\":null");
    }

    [Fact]
    public void Drain_empties_the_buffer_so_second_drain_is_empty()
    {
        var recorder = new WorkflowHttpCallRecorder();
        new WorkflowHttpCallSink(recorder, "n", "HttpRequest", new Reeve.Infrastructure.Security.OpenEgressAlerts()).Record(new HttpCallRecord("GET", "h", "/p", 200, 1, null));
        recorder.DrainEntries(Guid.NewGuid()).Should().ContainSingle();
        recorder.DrainEntries(Guid.NewGuid()).Should().BeEmpty();
    }
}
