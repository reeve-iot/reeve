using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Security;
using Xunit;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class WorkflowHttpCallRecorderTests
{
    private readonly FakeTimeProvider clock = new(new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero));

    private static WorkflowHttpCallSink Sink(IWorkflowHttpCallRecorder recorder) =>
        new(recorder, nodeId: "node-1", blockTypeId: "HttpRequest", openAlerts: new OpenEgressAlerts());

    [Fact]
    public void Sink_records_into_recorder_as_node_attributed_call_with_summary()
    {
        var recorder = new WorkflowHttpCallRecorder(clock);
        Sink(recorder).Record(new HttpCallRecord("GET", "api.example.com", "/v1/x", StatusCode: 200, DurationMs: 42, Error: null));

        var call = recorder.Drain().Should().ContainSingle().Subject;
        call.NodeId.Should().Be("node-1");
        call.BlockTypeId.Should().Be("HttpRequest");
        call.Level.Should().Be(LogEntryLevel.Info);
        call.Message.Should().Be("HTTP GET api.example.com/v1/x -> 200 in 42ms");
        using var data = JsonDocument.Parse(call.DataJson);
        data.RootElement.EnumerateObject().Select(member => member.Name)
            .Should().Equal("method", "host", "path", "status", "durationMs");
        data.RootElement.GetProperty("host").GetString().Should().Be("api.example.com");
        data.RootElement.GetProperty("status").GetInt32().Should().Be(200);
        data.RootElement.GetProperty("durationMs").GetInt64().Should().Be(42);
    }

    [Fact]
    public void A_call_is_stamped_when_it_is_recorded_and_not_when_it_is_drained()
    {
        var recorder = new WorkflowHttpCallRecorder(clock);
        var recorded = clock.GetUtcNow();
        Sink(recorder).Record(new HttpCallRecord("GET", "h", "/p", 200, 1, null));
        clock.Advance(TimeSpan.FromMinutes(5));

        recorder.Drain().Should().ContainSingle().Which.RecordedAt.Should().Be(recorded);
    }

    [Fact]
    public void A_path_with_characters_json_must_escape_stays_valid_json()
    {
        var recorder = new WorkflowHttpCallRecorder(clock);
        var path = "/a\\b\"c\u0001\n";
        Sink(recorder).Record(new HttpCallRecord("GET", "h", path, 200, 1, null));

        using var data = JsonDocument.Parse(recorder.Drain().Single().DataJson);
        data.RootElement.GetProperty("path").GetString().Should().Be(path);
    }

    [Fact]
    public void Faulted_call_is_recorded_as_warning()
    {
        var recorder = new WorkflowHttpCallRecorder(clock);
        Sink(recorder).Record(new HttpCallRecord("GET", "down.example.com", "/p", null, 5, "HttpRequestException"));

        var call = recorder.Drain().Single();
        call.Level.Should().Be(LogEntryLevel.Warning);
        using var data = JsonDocument.Parse(call.DataJson);
        data.RootElement.GetProperty("status").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public void An_unanswered_call_says_no_response_came()
    {
        var recorder = new WorkflowHttpCallRecorder(clock);
        Sink(recorder).Record(new HttpCallRecord("GET", "slow.example.com", "/p", null, 5003, LoggingHttpHandler.NoResponseError));

        var call = recorder.Drain().Single();
        call.Level.Should().Be(LogEntryLevel.Warning);
        call.Message.Should().Be("HTTP GET slow.example.com/p -> no response in 5003ms");
    }

    [Fact]
    public void Drain_empties_the_buffer_so_second_drain_is_empty()
    {
        var recorder = new WorkflowHttpCallRecorder(clock);
        Sink(recorder).Record(new HttpCallRecord("GET", "h", "/p", 200, 1, null));
        recorder.Drain().Should().ContainSingle();
        recorder.Drain().Should().BeEmpty();
    }
}
