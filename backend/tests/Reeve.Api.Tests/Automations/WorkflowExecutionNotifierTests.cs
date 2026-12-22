using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Api.Hubs;
using Reeve.Api.Services;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Api.Tests.Automations;

public sealed class WorkflowExecutionNotifierTests
{
    [Fact]
    public async Task Node_values_sent_to_signalr_mask_nested_secrets_and_preserve_siblings()
    {
        var clients = Substitute.For<IHubClients>();
        var proxy = Substitute.For<IClientProxy>();
        var sent = new List<(string Method, object?[] Arguments)>();
        var method = string.Empty;
        clients.Group(Arg.Any<string>()).Returns(proxy);
        proxy.SendCoreAsync(
                Arg.Do<string>(name => method = name),
                Arg.Do<object?[]>(arguments => sent.Add((method, arguments))),
                Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var hubContext = Substitute.For<IHubContext<WorkflowExecutionHub>>();
        hubContext.Clients.Returns(clients);
        var notifier = new WorkflowExecutionNotifier(
            hubContext, Options.Create(new WorkflowOptions { MaxPayloadValueBytes = 128 }));
        var workflowId = Guid.NewGuid();
        var executionId = Guid.NewGuid();
        var inputs = NodeValues("INPUT-SECRET");
        var outputs = NodeValues("OUTPUT-SECRET");

        await notifier.NotifyNodeStartedAsync(workflowId, executionId, "start", inputs);
        await notifier.NotifyNodeCompletedAsync(workflowId, executionId, "complete", inputs, outputs, 12);
        await notifier.NotifyNodeFailedAsync(workflowId, executionId, "failed", inputs, "failed", 13);

        sent.Should().HaveCount(3);
        sent.Select(message => message.Method).Should().Equal("NodeStarted", "NodeCompleted", "NodeFailed");
        var started = JsonElement.Parse(JsonSerializer.Serialize(sent[0].Arguments[0]));
        started.GetProperty("Inputs").GetProperty("outer").GetProperty("middle")
            .GetProperty("password").GetString().Should().Be("***");
        started.GetProperty("Inputs").GetProperty("outer").GetProperty("middle").GetProperty("displayName")
            .GetString().Should().Be("home");

        var completed = JsonElement.Parse(JsonSerializer.Serialize(sent[1].Arguments[0]));
        sent[0].Arguments[0]!.GetType().GetProperty("Inputs")!.GetValue(sent[0].Arguments[0])
            .Should().BeSameAs(sent[1].Arguments[0]!.GetType().GetProperty("Inputs")!.GetValue(sent[1].Arguments[0]));
        completed.GetProperty("Inputs").GetProperty("outer").GetProperty("middle").GetProperty("password")
            .GetString().Should().Be("***");
        completed.GetProperty("Outputs").GetProperty("outer").GetProperty("middle").GetProperty("password")
            .GetString().Should().Be("***");
        completed.GetProperty("Outputs").GetProperty("outer").GetProperty("middle").GetProperty("displayName")
            .GetString().Should().Be("output-home");
        completed.GetProperty("Outputs").GetProperty("budgetProbe").GetString()
            .Should().EndWith("...[truncated]");

        var failed = JsonElement.Parse(JsonSerializer.Serialize(sent[2].Arguments[0]));
        failed.GetProperty("Inputs").GetProperty("outer").GetProperty("middle").GetProperty("password")
            .GetString().Should().Be("***");
        failed.GetProperty("Error").GetString().Should().Be("failed");
        var serialized = string.Join(" ", sent.Select(message => JsonSerializer.Serialize(message.Arguments[0])));
        serialized.Should().NotContain("INPUT-SECRET").And.NotContain("OUTPUT-SECRET");
    }

    [Fact]
    public async Task Node_failed_error_is_capped_and_does_not_forward_the_uncapped_secret()
    {
        var clients = Substitute.For<IHubClients>();
        var proxy = Substitute.For<IClientProxy>();
        object?[]? arguments = null;
        clients.Group(Arg.Any<string>()).Returns(proxy);
        proxy.SendCoreAsync(Arg.Any<string>(), Arg.Do<object?[]>(value => arguments = value), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var hub = Substitute.For<IHubContext<WorkflowExecutionHub>>();
        hub.Clients.Returns(clients);
        var notifier = new WorkflowExecutionNotifier(hub, Options.Create(new WorkflowOptions { MaxPayloadValueBytes = 16 }));
        const string secretError = "PRIVATE-DIAGNOSTIC-DETAIL-DO-NOT-SEND";

        await notifier.NotifyNodeFailedAsync(Guid.NewGuid(), Guid.NewGuid(), "node",
            new Dictionary<string, object?>(), secretError, 1);

        var serialized = JsonSerializer.Serialize(arguments);
        serialized.Should().NotContain(secretError);
        var error = JsonElement.Parse(serialized)[0].GetProperty("Error").GetString()!;
        error.Should().StartWith("PRIVATE-").And.EndWith("...[truncated]")
            .And.HaveLength(16 + "...[truncated]".Length);
    }

    private static IReadOnlyDictionary<string, object?> NodeValues(string secret) => new Dictionary<string, object?>
    {
        ["outer"] = new Dictionary<string, object?>
        {
            ["middle"] = new Dictionary<string, object?>
            {
                ["password"] = secret,
                ["displayName"] = secret.StartsWith("OUTPUT", StringComparison.Ordinal) ? "output-home" : "home",
            },
        },
        ["budgetProbe"] = new string('x', 200),
    };
}
