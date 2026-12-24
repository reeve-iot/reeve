using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Security;
using Xunit;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class WorkflowHttpCallSinkBlockedEgressTests
{
    private sealed class FakeRecorder : IBlockedEgressRecorder
    {
        public readonly List<BlockedEgressSignal> Signals = new();
        public void Record(BlockedEgressSignal signal) => Signals.Add(signal);
    }

    [Fact]
    public void Ssrf_block_records_signal_with_subsystem_execution_and_actor()
    {
        var exec = Guid.NewGuid();
        var actor = Guid.NewGuid();
        var rec = new FakeRecorder();
        var runLog = new WorkflowHttpCallRecorder(TimeProvider.System);
        var sink = new WorkflowHttpCallSink(runLog, "node-1", "HttpRequest",
            new OpenEgressAlerts(), blockedEgress: rec, subsystem: "core:workflow-http", workflowExecutionId: exec, actorUserId: actor);

        sink.Record(new HttpCallRecord("GET", "10.0.0.9", "/p", StatusCode: null, DurationMs: 3,
            Error: nameof(SsrfBlockedException)));

        var s = rec.Signals.Should().ContainSingle().Subject;
        s.Subsystem.Should().Be("core:workflow-http");
        s.Reason.Should().Be(nameof(SsrfBlockedException));
        s.Host.Should().Be("10.0.0.9");
        s.WorkflowExecutionId.Should().Be(exec);
        s.ActorUserId.Should().Be(actor);
        runLog.Drain().Should().ContainSingle().Which.Level.Should().Be(LogEntryLevel.Warning);
    }

    [Fact]
    public void Ssrf_block_records_structured_reason_ip_and_port_when_handler_supplies_them()
    {
        var exec = Guid.NewGuid();
        var rec = new FakeRecorder();
        var sink = new WorkflowHttpCallSink(new WorkflowHttpCallRecorder(TimeProvider.System), "n", "HttpRequest",
            new OpenEgressAlerts(), blockedEgress: rec, subsystem: "core:workflow-http", workflowExecutionId: exec, actorUserId: Guid.NewGuid());

        sink.Record(new HttpCallRecord("GET", "10.0.0.9", "/p", StatusCode: null, DurationMs: 3,
            Error: nameof(SsrfBlockedException), BlockReason: nameof(SsrfBlockReason.BlockedPrivateIp),
            ResolvedIp: "10.0.0.9", BlockedPort: 8080));

        var s = rec.Signals.Should().ContainSingle().Subject;
        s.Reason.Should().Be(nameof(SsrfBlockReason.BlockedPrivateIp));
        s.ResolvedIp.Should().Be("10.0.0.9");
        s.Port.Should().Be(8080);
    }

    [Fact]
    public void Non_ssrf_fault_records_no_signal_but_still_appends_run_log()
    {
        var rec = new FakeRecorder();
        var runLog = new WorkflowHttpCallRecorder(TimeProvider.System);
        var sink = new WorkflowHttpCallSink(runLog, "n", "CSharpScript",
            new OpenEgressAlerts(), blockedEgress: rec, subsystem: "core:script", workflowExecutionId: Guid.NewGuid(), actorUserId: Guid.NewGuid());

        sink.Record(new HttpCallRecord("GET", "down.example.com", "/p", null, 5, "HttpRequestException"));

        rec.Signals.Should().BeEmpty();
        runLog.Drain().Should().ContainSingle();
    }

    [Fact]
    public void A_workflows_allowed_call_clears_the_denial_of_the_same_host_and_port_only()
    {
        var open = new OpenEgressAlerts();
        var denied = new BlockedEgressSignal("api.example.com", 443, "https", null, "HostNotAllowlisted", "core:workflow-http", null, null, Guid.NewGuid(), null);
        var fingerprint = EgressAlertFingerprint.TryCreate(denied)!;
        open.MarkOpen(fingerprint);
        var sink = new WorkflowHttpCallSink(new WorkflowHttpCallRecorder(TimeProvider.System), "n", "HttpRequest", subsystem: "core:workflow-http", openAlerts: open);

        sink.Record(new HttpCallRecord("GET", "api.example.com", "/p", 200, 1, null, Port: 80));
        sink.Record(new HttpCallRecord("GET", "api.example.com", "/p", null, 1, "HttpRequestException", Port: 443));
        open.Clears.TryRead(out _).Should().BeFalse("another port, and a call that failed before a response, clear nothing");

        sink.Record(new HttpCallRecord("GET", "api.example.com", "/p", 200, 1, null, Port: 443));
        open.Clears.TryRead(out var cleared).Should().BeTrue();
        cleared.Fingerprint.Should().Be(fingerprint.Hash);
    }
}
