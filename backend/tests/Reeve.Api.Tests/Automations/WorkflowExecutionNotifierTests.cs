using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Api.Hubs;
using Reeve.Api.Services;
using Reeve.Infrastructure.Configuration;
using Reeve.Tests.Shared;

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
            hubContext, new WatcherRegistry(true), Options.Create(new WorkflowOptions { MaxPayloadValueBytes = 128 }));
        var workflowId = Guid.NewGuid();
        var executionId = Guid.NewGuid();
        var inputs = NodeValues("INPUT-SECRET");
        var outputs = NodeValues("OUTPUT-SECRET");

        await notifier.NotifyNodeStartedAsync(workflowId, executionId, "start", inputs);
        await notifier.NotifyNodeCompletedAsync(workflowId, executionId, "complete", inputs, outputs, 12);
        await notifier.NotifyNodeFailedAsync(workflowId, executionId, "failed", inputs, "failed", 13);

        sent.Should().HaveCount(3);
        sent.Select(message => message.Method).Should().Equal("NodeStarted", "NodeCompleted", "NodeFailed");
        var started = JsonDocument.Parse(JsonSerializer.Serialize(sent[0].Arguments[0])).RootElement;
        started.GetProperty("Inputs").GetProperty("outer").GetProperty("middle")
            .GetProperty("password").GetString().Should().Be("***");
        started.GetProperty("Inputs").GetProperty("outer").GetProperty("middle").GetProperty("displayName")
            .GetString().Should().Be("home");

        var completed = JsonDocument.Parse(JsonSerializer.Serialize(sent[1].Arguments[0])).RootElement;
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

        var failed = JsonDocument.Parse(JsonSerializer.Serialize(sent[2].Arguments[0])).RootElement;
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
        var notifier = new WorkflowExecutionNotifier(hub, new WatcherRegistry(true), Options.Create(new WorkflowOptions { MaxPayloadValueBytes = 16 }));
        const string secretError = "PRIVATE-DIAGNOSTIC-DETAIL-DO-NOT-SEND";

        await notifier.NotifyNodeFailedAsync(Guid.NewGuid(), Guid.NewGuid(), "node",
            new Dictionary<string, object?>(), secretError, 1);

        var serialized = JsonSerializer.Serialize(arguments);
        serialized.Should().NotContain(secretError);
        var error = JsonDocument.Parse(serialized).RootElement[0].GetProperty("Error").GetString()!;
        error.Should().StartWith("PRIVATE-").And.EndWith("...[truncated]")
            .And.HaveLength(16 + "...[truncated]".Length);
    }

    [Fact]
    public async Task Unwatched_workflow_does_not_sanitize_or_send_node_payloads()
    {
        var clients = Substitute.For<IHubClients>();
        var hub = Substitute.For<IHubContext<WorkflowExecutionHub>>();
        hub.Clients.Returns(clients);
        var notifier = new WorkflowExecutionNotifier(hub, new WatcherRegistry(false), Options.Create(new WorkflowOptions()));
        var unreadable = new UnreadableValues();

        await notifier.NotifyNodeStartedAsync(Guid.NewGuid(), Guid.NewGuid(), "node", unreadable);

        clients.DidNotReceive().Group(Arg.Any<string>());
    }

    [Fact]
    public async Task Unwatched_completed_and_failed_events_do_not_read_or_send_payloads()
    {
        var clients = Substitute.For<IHubClients>();
        var hub = Substitute.For<IHubContext<WorkflowExecutionHub>>();
        hub.Clients.Returns(clients);
        var notifier = new WorkflowExecutionNotifier(hub, new WatcherRegistry(false), Options.Create(new WorkflowOptions()));
        var unreadable = new UnreadableValues();

        await notifier.NotifyNodeCompletedAsync(Guid.NewGuid(), Guid.NewGuid(), "node", unreadable, unreadable, 1);
        await notifier.NotifyNodeFailedAsync(Guid.NewGuid(), Guid.NewGuid(), "node", unreadable, "failure", 1);

        clients.DidNotReceive().Group(Arg.Any<string>());
    }

    [Fact]
    public async Task Unwatched_path_allocates_nothing_after_warmup()
    {
        var clients = Substitute.For<IHubClients>();
        var hub = Substitute.For<IHubContext<WorkflowExecutionHub>>();
        hub.Clients.Returns(clients);
        var notifier = new WorkflowExecutionNotifier(hub, new WatcherRegistry(false), Options.Create(new WorkflowOptions()));
        var workflowId = Guid.NewGuid();
        var executionId = Guid.NewGuid();
        var inputs = new Dictionary<string, object?>();
        await notifier.NotifyNodeStartedAsync(workflowId, executionId, "node", inputs);

        var allocated = ThreadAllocations.During(1000, () => _ = notifier.NotifyNodeStartedAsync(workflowId, executionId, "node", inputs));

        allocated.Should().Be(0);
    }

    [Fact]
    public async Task Watcher_receives_sanitized_node_updates()
    {
        var clients = Substitute.For<IHubClients>();
        var proxy = Substitute.For<IClientProxy>();
        object?[]? sent = null;
        clients.Group(Arg.Any<string>()).Returns(proxy);
        proxy.SendCoreAsync(Arg.Any<string>(), Arg.Do<object?[]>(args => sent = args), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var hub = Substitute.For<IHubContext<WorkflowExecutionHub>>();
        hub.Clients.Returns(clients);
        var notifier = new WorkflowExecutionNotifier(hub, new WatcherRegistry(true), Options.Create(new WorkflowOptions()));

        await notifier.NotifyNodeStartedAsync(Guid.NewGuid(), Guid.NewGuid(), "node", NodeValues("PRIVATE"));

        JsonSerializer.Serialize(sent).Should().NotContain("PRIVATE").And.Contain("***");
    }

    [Fact]
    public async Task Joining_mid_run_enables_delivery_of_later_node_events()
    {
        var clients = Substitute.For<IHubClients>();
        var proxy = Substitute.For<IClientProxy>();
        var sends = 0;
        clients.Group(Arg.Any<string>()).Returns(proxy);
        proxy.SendCoreAsync(Arg.Any<string>(), Arg.Any<object?[]>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                sends++;
                return Task.CompletedTask;
            });
        var hub = Substitute.For<IHubContext<WorkflowExecutionHub>>();
        hub.Clients.Returns(clients);
        var watchers = new WatcherRegistry(false);
        var notifier = new WorkflowExecutionNotifier(hub, watchers, Options.Create(new WorkflowOptions()));

        await notifier.NotifyNodeStartedAsync(Guid.NewGuid(), Guid.NewGuid(), "first", NodeValues("private"));
        watchers.HasWatchersValue = true;
        await notifier.NotifyNodeCompletedAsync(Guid.NewGuid(), Guid.NewGuid(), "later", NodeValues("private"), NodeValues("private"), 1);

        sends.Should().Be(1);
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

    private sealed class WatcherRegistry(bool hasWatchers) : IWorkflowWatcherRegistry
    {
        public bool HasWatchersValue { get; set; } = hasWatchers;
        public Task AddAsync(Guid workflowId, string connectionId) => Task.CompletedTask;
        public Task RemoveAsync(Guid workflowId, string connectionId) => Task.CompletedTask;
        public Task RemoveConnectionAsync(string connectionId) => Task.CompletedTask;
        public bool HasWatchers(Guid workflowId) => HasWatchersValue;
        public Task RefreshAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class UnreadableValues : IReadOnlyDictionary<string, object?>
    {
        public int Count => throw new InvalidOperationException("Unwatched payload was enumerated.");
        public IEnumerable<string> Keys => throw new InvalidOperationException("Unwatched payload was enumerated.");
        public IEnumerable<object?> Values => throw new InvalidOperationException("Unwatched payload was enumerated.");
        public object? this[string key] => throw new InvalidOperationException("Unwatched payload was read.");
        public bool ContainsKey(string key) => throw new InvalidOperationException("Unwatched payload was read.");
        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() =>
            throw new InvalidOperationException("Unwatched payload was enumerated.");
        public bool TryGetValue(string key, out object? value) =>
            throw new InvalidOperationException("Unwatched payload was read.");
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
