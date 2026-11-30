using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Api.Hubs;
using Reeve.Api.Services;
using Reeve.Infrastructure.Configuration;
using ReeveWorkflow.Debug;

namespace Reeve.Api.Tests.Automations;

public sealed class WorkflowDebugNotifierTests
{
    [Fact]
    public async Task Library_snapshot_event_shapes_are_masked_before_they_reach_the_hub()
    {
        var (sent, hub) = Capture();
        var notifier = new WorkflowDebugNotifier(hub, Options.Create(new WorkflowOptions { MaxPayloadValueBytes = 1024 }));
        var inputs = JsonSerializer.Serialize(new Dictionary<string, object?>
            { ["outer"] = new Dictionary<string, object?> { ["password"] = "PAUSE-SECRET", ["label"] = "safe" } });
        var variables = JsonSerializer.Serialize(new Dictionary<string, object?>
            { ["node"] = new Dictionary<string, object?> { ["token"] = "VARIABLE-SECRET" } });
        var pausePayload = JsonSerializer.Serialize(new WorkflowDebugSnapshotResponse(
            Guid.NewGuid(), Guid.NewGuid(), "node", DateTimeOffset.UtcNow, inputs, null, variables, "{}"));
        await notifier.NotifyPausedAsync(Guid.NewGuid(), pausePayload);

        var nodeOutputs = JsonSerializer.Serialize(new Dictionary<string, object?>
            { ["outer"] = new Dictionary<string, object?> { ["password"] = "CAPTURE-SECRET" } });
        await notifier.NotifySnapshotCapturedAsync(Guid.NewGuid(), $"{{\"nodeId\":\"n\",\"outputsJson\":{nodeOutputs}}}");

        var delivered = string.Join(" ", sent.Select(message => message.Payload));
        delivered.Should().NotContain("PAUSE-SECRET").And.NotContain("VARIABLE-SECRET").And.NotContain("CAPTURE-SECRET");
        sent[0].Payload.Should().Contain("safe");
        sent.Should().HaveCount(2);
    }

    [Fact]
    public async Task Library_truncated_snapshot_preview_is_redacted_before_broadcast()
    {
        var (sent, hub) = Capture();
        var notifier = new WorkflowDebugNotifier(hub, Options.Create(new WorkflowOptions { MaxPayloadValueBytes = 1024 }));
        var raw = JsonSerializer.Serialize(new Dictionary<string, object?>
            { ["password"] = "PREVIEW-SECRET", ["large"] = new string('x', 1_100_000) });
        var truncated = WorkflowDebugSessionService.TruncateSnapshotJson(raw);
        var payload = JsonSerializer.Serialize(new WorkflowDebugSnapshotResponse(
            Guid.NewGuid(), Guid.NewGuid(), "node", DateTimeOffset.UtcNow, truncated, null, "{}", "{}"));
        await notifier.NotifyPausedAsync(Guid.NewGuid(), payload);

        sent.Single().Payload.Should().NotContain("PREVIEW-SECRET");
    }

    [Fact]
    public async Task Unparseable_or_unknown_output_shapes_are_redacted_case_insensitively()
    {
        var (sent, hub) = Capture();
        var notifier = new WorkflowDebugNotifier(hub, Options.Create(new WorkflowOptions { MaxPayloadValueBytes = 1024 }));
        await notifier.NotifySnapshotCapturedAsync(Guid.NewGuid(),
            "{\"OUTPUTSJSON\":\"not-json SECRET-UNKNOWN\",\"VariablesJson\":17}");

        var text = sent.Single().Payload;
        text.Should().NotContain("SECRET-UNKNOWN");
        text.Should().Contain("***");
    }

    [Fact]
    public async Task Snapshot_captured_keeps_non_secret_siblings_and_the_node_id()
    {
        var (sent, hub) = Capture();
        var notifier = new WorkflowDebugNotifier(hub, Options.Create(new WorkflowOptions { MaxPayloadValueBytes = 1024 }));
        var outputs = JsonSerializer.Serialize(new Dictionary<string, object?>
            { ["outer"] = new Dictionary<string, object?> { ["password"] = "SIBLING-SECRET", ["label"] = "SIBLING-VISIBLE" } });
        await notifier.NotifySnapshotCapturedAsync(Guid.NewGuid(), $"{{\"nodeId\":\"node-1\",\"outputsJson\":{outputs}}}");

        sent.Single().Payload.Should().Contain("SIBLING-VISIBLE").And.Contain("node-1").And.NotContain("SIBLING-SECRET");
    }

    [Fact]
    public async Task A_node_id_with_a_quote_makes_the_root_invalid_and_nothing_is_forwarded()
    {
        var (sent, hub) = Capture();
        var notifier = new WorkflowDebugNotifier(hub, Options.Create(new WorkflowOptions { MaxPayloadValueBytes = 1024 }));
        await notifier.NotifySnapshotCapturedAsync(Guid.NewGuid(),
            "{\"nodeId\":\"a\"b\",\"outputsJson\":{\"password\":\"QUOTE-SECRET\",\"v\":1}}");

        sent.Single().Payload.Should().NotContain("QUOTE-SECRET");
    }

    [Fact]
    public async Task An_array_shaped_output_is_redacted()
    {
        var (sent, hub) = Capture();
        var notifier = new WorkflowDebugNotifier(hub, Options.Create(new WorkflowOptions { MaxPayloadValueBytes = 1024 }));
        await notifier.NotifySnapshotCapturedAsync(Guid.NewGuid(),
            "{\"nodeId\":\"n\",\"outputsJson\":[{\"password\":\"ARRAY-SECRET\"}]}");

        sent.Single().Payload.Should().NotContain("ARRAY-SECRET");
    }

    private static (List<(string Method, string Payload)> Sent, IHubContext<WorkflowDebugHub> Hub) Capture()
    {
        var clients = Substitute.For<IHubClients>();
        var proxy = Substitute.For<IClientProxy>();
        var sent = new List<(string, string)>();
        var method = string.Empty;
        clients.Group(Arg.Any<string>()).Returns(proxy);
        proxy.SendCoreAsync(Arg.Do<string>(name => method = name), Arg.Do<object?[]>(args => sent.Add((method, (string)args[0]!))),
            Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        var hub = Substitute.For<IHubContext<WorkflowDebugHub>>();
        hub.Clients.Returns(clients);
        return (sent, hub);
    }
}
