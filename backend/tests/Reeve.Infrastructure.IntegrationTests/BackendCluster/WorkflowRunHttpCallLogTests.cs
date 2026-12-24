using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Workflows.Grains;
using Reeve.PluginPackaging.Hosts;
using ReeveWorkflow.Blocks;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;
using ReeveWorkflow.Machine.Kernel;
using Xunit;
using GraphStep = Reeve.Tests.Shared.GraphStep;
using MachineGraphs = Reeve.Tests.Shared.MachineGraphs;

namespace Reeve.Infrastructure.IntegrationTests.BackendCluster;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowRunHttpCallLogTests : IAsyncDisposable
{
    private const string Probe = ProbeLeafBlock.TypeId;

    private const string Host = "93.184.216.34";

    private readonly StubEndpoint endpoint = new();

    private WorkflowRunWorld world = null!;

    public async ValueTask DisposeAsync() => await world.DisposeAsync();

    [Fact]
    public async Task An_answered_a_failing_and_an_unanswered_call_each_leave_a_line()
    {
        await StartAsync();
        var id = await RunAsync(MachineGraphs.Chain(
            Request("ok", "/ok"), Request("refused", "/refused"), Request("slow", "/slow", ("TimeoutSeconds", 1))));

        var entries = await LinesAsync(id);

        entries.Select(entry => entry.NodeId).Should().Equal("ok", "refused", "slow");
        entries.Select(entry => entry.BlockTypeId).Should().OnlyContain(type => type == "HttpRequest");
        entries.Select(entry => entry.Level).Should().Equal(LogEntryLevel.Info, LogEntryLevel.Warning, LogEntryLevel.Warning);
        entries[0].Message.Should().StartWith($"HTTP GET {Host}/ok -> 200 in ");
        entries[1].Message.Should().StartWith($"HTTP GET {Host}/refused -> HttpRequestException in ");
        entries[2].Message.Should().StartWith($"HTTP GET {Host}/slow -> no response in ");
        using var data = JsonDocument.Parse(entries[2].DataJson!);
        data.RootElement.GetProperty("status").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Calls_in_a_loop_a_branch_and_a_caught_try_leave_their_lines(bool recordsLogEntries)
    {
        await StartAsync();
        var id = await RunAsync(
            MachineGraphs.Chain(
                MachineGraphs.ForLoop("loop", 2, MachineGraphs.Body(Request("looped", "/looped"))),
                MachineGraphs.IfElse(
                    "if", true, MachineGraphs.Body(Request("then", "/then")), MachineGraphs.Body(Request("else", "/else"))),
                MachineGraphs.TryCatch(
                    "try",
                    MachineGraphs.Body(Request("thrown", "/fail", ("ThrowOnFailure", true))),
                    MachineGraphs.Body(Request("caught", "/caught")),
                    MachineGraphs.Body(new GraphStep("fin", Probe)))),
            recordsLogEntries);

        var entries = await LinesAsync(id);

        entries.Select(entry => (entry.NodeId, entry.IterationIndex)).Should().Equal(
            ("looped", 0), ("looped", 1), ("then", null), ("thrown", null), ("caught", null));
        entries.Single(entry => entry.NodeId == "thrown").Message.Should().Contain("-> 500 in ");
    }

    [Fact]
    public async Task A_call_of_a_called_workflow_is_a_line_of_the_root_run_with_its_call_stack()
    {
        await StartAsync(callee: [("inner", Probe)]);
        await world.RewriteDefinitionAsync(world.CalleeId, MachineGraphs.Chain(Request("inner", "/inner")));
        var id = await RunAsync(null);

        var line = (await LinesAsync(id)).Should().ContainSingle().Subject;

        line.NodeId.Should().Be("inner");
        line.CallStackJson.Should().Contain(world.CalleeId.ToString());
    }

    [Fact]
    public async Task A_run_that_parks_between_two_calls_and_goes_on_in_another_silo_has_one_line_for_each()
    {
        await StartAsync(silos: 2);
        world.Waits.Trigger("w", ["k"]);
        await world.RewriteDefinitionAsync(world.WorkflowId, MachineGraphs.Chain(
            Request("first", "/first"), new GraphStep("w", WaitBlock.DefaultTypeId), Request("second", "/second")));
        var id = await world.AdmitAsync();
        await world.Grain(world.Cluster.Silos[0], id).Run();
        var parked = await world.ParkedAsync(id);
        (await LinesAsync(id)).Select(entry => entry.NodeId).Should().Equal("first");
        var first = await world.HostOfAsync(id);
        var other = world.Cluster.Silos.Single(silo => silo.Name != first.Name);
        await world.Cluster.StopAsync(first);

        await world.Grain(other, id).Deliver(new WorkflowRunDelivery("k", parked.WaitSequence, null, null));

        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Completed);
        (await LinesAsync(id)).Select(entry => entry.NodeId).Should().Equal("first", "second");
    }

    [Fact]
    public async Task The_lines_of_a_retried_run_carry_the_attempt_that_made_the_call()
    {
        await StartAsync();
        var id = await RunAsync(
            MachineGraphs.Chain(Request("flaky", "/flaky", ("ThrowOnFailure", true))),
            retry: new WorkflowRetryPolicy { MaxAttempts = 2, BackoffStrategy = "fixed", InitialDelayMs = 1 });

        var entries = await LinesAsync(id);

        entries.Select(entry => entry.AttemptNumber).Should().Equal(1, 2);
        entries[0].Message.Should().Contain("-> 500 in ");
        entries[1].Message.Should().Contain("-> 200 in ");
    }

    [Fact]
    public async Task A_cancelled_run_keeps_the_line_of_the_call_it_interrupted()
    {
        await StartAsync();
        await world.RewriteDefinitionAsync(world.WorkflowId, MachineGraphs.Chain(Request("slow", "/slow", ("TimeoutSeconds", 3600))));
        var id = await world.AdmitAsync();
        var grain = world.Grain(world.Cluster.Silos[0], id);
        await grain.Run();
        await endpoint.SlowReached.Task.WaitAsync(WorkflowRunWorld.Generous, TestContext.Current.CancellationToken);

        await grain.Cancel();

        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Cancelled);
        (await LinesAsync(id)).Should().ContainSingle().Which.Message.Should().StartWith($"HTTP GET {Host}/slow -> no response in ");
    }

    [Fact]
    public async Task No_query_string_and_no_header_value_reaches_the_log()
    {
        await StartAsync();
        var id = await RunAsync(MachineGraphs.Chain(Request(
            "h", "/private?token=query-secret", ("Headers", new Dictionary<string, string> { ["X-Api-Key"] = "header-secret" }))));

        var stored = await world.EntriesAsync(id);

        endpoint.Requests.Should().ContainSingle().Which.Should().Be(("/private?token=query-secret", "header-secret"));
        stored.Should().ContainSingle(entry => entry.BlockTypeId == "HttpRequest");
        stored.Select(entry => $"{entry.Message} {entry.DataJson}").Should()
            .NotContain(text => text.Contains("query-secret") || text.Contains("header-secret") || text.Contains("token"));
    }

    private async Task StartAsync(int silos = 1, IReadOnlyList<(string, string)>? callee = null)
    {
        world = await WorkflowRunWorld.StartAsync(
            silos, callee is null ? [("call", Probe)] : [("call", "SubWorkflow")], new WorkflowRunWorldSettings
            {
                StoredPrograms = true,
                Callee = callee,
                ExtraBlocks =
                [
                    new SsrfGuardedHttpRequestBlockFactory(), new ForLoopBlockFactory(), new IfElseBlockFactory(), new TryCatchBlockFactory(),
                ],
                Services = services =>
                {
                    services.AddHttpClient("workflow-http-request").ConfigurePrimaryHttpMessageHandler(() => new StubHandler(endpoint));
                    services.AddSingleton(new SsrfGuard(
                        Options.Create(new SsrfGuardOptions()), NullLogger<SsrfGuard>.Instance, HostTlsTrust.None,
                        CertificateRejectionAlertReporter.None));
                    services.AddSingleton<OpenEgressAlerts>();
                },
            });
    }

    private async Task<Guid> RunAsync(
        WorkflowDefinition? graph, bool recordsLogEntries = true, WorkflowRetryPolicy? retry = null)
    {
        if (graph is not null)
            await world.RewriteDefinitionAsync(world.WorkflowId, graph);
        var id = await world.AdmitAsync(recordsLogEntries: recordsLogEntries, retry: retry);
        await world.Grain(world.Cluster.Silos[0], id).Run();
        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Completed);
        return id;
    }

    private async Task<IReadOnlyList<WorkflowExecutionLogEntry>> LinesAsync(Guid id) =>
        [.. (await world.EntriesAsync(id)).Where(entry => entry.Message.StartsWith("HTTP ", StringComparison.Ordinal)
            && entry.DataJson is not null)];

    private static GraphStep Request(string node, string path, params (string Name, object Value)[] config) => new(node, "HttpRequest")
    {
        Config = new Dictionary<string, object?>(config.Select(entry => KeyValuePair.Create(entry.Name, (object?)entry.Value)))
        {
            ["Url"] = $"http://{Host}{path}",
            ["Method"] = "GET",
        },
    };

    private sealed class StubEndpoint
    {
        private int flaky;

        public TaskCompletionSource SlowReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ConcurrentQueue<(string PathAndQuery, string? ApiKey)> Requests { get; } = new();

        public async Task<HttpResponseMessage> AnswerAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Enqueue((
                request.RequestUri!.PathAndQuery,
                request.Headers.TryGetValues("X-Api-Key", out var values) ? values.Single() : null));
            switch (request.RequestUri.AbsolutePath)
            {
                case "/refused":
                    throw new HttpRequestException("Connection refused.");
                case "/slow":
                    SlowReached.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    break;
                case "/fail":
                    return new HttpResponseMessage(HttpStatusCode.InternalServerError);
                case "/flaky" when Interlocked.Increment(ref flaky) == 1:
                    return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("stubbed") };
        }
    }

    private sealed class StubHandler(StubEndpoint endpoint) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            endpoint.AnswerAsync(request, cancellationToken);
    }
}
