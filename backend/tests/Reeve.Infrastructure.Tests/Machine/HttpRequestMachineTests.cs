using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Tests.Security;
using Reeve.Tests.Shared;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Testing;
using Xunit;

namespace Reeve.Infrastructure.Tests.Machine;

public sealed class HttpRequestMachineTests
{
    private const int HangGuardMilliseconds = 120_000;

    private const string AdmittedHost = "93.184.216.34";

    private sealed class RecordingBlocked : IBlockedEgressRecorder
    {
        public List<BlockedEgressSignal> Signals { get; } = [];

        public void Record(BlockedEgressSignal signal)
        {
            lock (Signals)
                Signals.Add(signal);
        }
    }

    private sealed class StubHandler(ReeveMachineEffects effects) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            effects.HttpRequests.Enqueue(request.RequestUri!.ToString());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("stubbed") });
        }
    }

    private static ReeveMachineWorldOptions Options(RecordingBlocked blocked) => new()
    {
        Mode = MachineLeafMode.Awaited,
        Configure = (services, effects) =>
        {
            services.AddHttpClient("workflow-http-request").ConfigurePrimaryHttpMessageHandler(_ => new StubHandler(effects));
            services.AddSingleton(TestEgressAllowlistProvider.GuardWith(new TestAllowlist { AllowedHosts = [AdmittedHost] }));
            services.AddSingleton<IBlockedEgressRecorder>(blocked);
            services.AddSingleton<IWorkflowHttpCallRecorder, WorkflowHttpCallRecorder>();
            services.AddSingleton<OpenEgressAlerts>();
        },
    };

    private static GraphStep Request(string url) => new("h", "HttpRequest")
    {
        Config = new Dictionary<string, object?> { ["Url"] = url, ["Method"] = "GET" },
    };

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task An_admitted_request_goes_to_the_stub_handler_once_and_its_response_is_the_nodes_output()
    {
        var graph = MachineGraphs.Chain(Request($"http://{AdmittedHost}/ok"), new GraphStep("after", "recording"));
        var blocked = new RecordingBlocked();
        var scenario = new MachineScenario("http admitted", () => ReeveMachineWorlds.Build(graph, new ReeveMachineEffects(), Options(blocked)));
        var cut = await MachineHarness.CutAnywhereAsync(scenario);
        var effects = new ReeveMachineEffects();

        var run = await new MachineReferenceDriver(ReeveMachineWorlds.Build(graph, effects, Options(blocked))).RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        cut.Cuts.Should().BeGreaterThan(0);
        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        effects.HttpRequests.Should().ContainSingle();
        ReeveMachineChecks.OutputOf(run, "h", "Success").GetBoolean().Should().BeTrue();
        ReeveMachineChecks.OutputOf(run, "h", "StatusCode").GetInt32().Should().Be(200);
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_host_the_guard_refuses_never_reaches_the_handler_and_is_recorded_as_a_blocked_signal()
    {
        var graph = MachineGraphs.Chain(Request("https://evil.example.com/x"), new GraphStep("after", "recording"));
        var blocked = new RecordingBlocked();
        var scenario = new MachineScenario("http refused", () => ReeveMachineWorlds.Build(graph, new ReeveMachineEffects(), Options(blocked)));
        await MachineHarness.CutAnywhereAsync(scenario);
        blocked.Signals.Clear();
        var effects = new ReeveMachineEffects();

        var run = await new MachineReferenceDriver(ReeveMachineWorlds.Build(graph, effects, Options(blocked))).RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        effects.HttpRequests.Should().BeEmpty();
        ReeveMachineChecks.OutputOf(run, "h", "Success").GetBoolean().Should().BeFalse();
        blocked.Signals.Should().ContainSingle().Which.Host.Should().Be("evil.example.com");
    }

    [Theory(Timeout = HangGuardMilliseconds)]
    [InlineData($"http://{AdmittedHost}/ok", 1, 0)]
    [InlineData("https://evil.example.com/x", 0, 1)]
    public async Task A_request_inside_a_try_is_sent_or_blocked_and_the_try_ends_the_run_completed(string url, int sent, int blockedSignals)
    {
        var graph = MachineGraphs.Chain(MachineGraphs.TryCatch(
            "tc",
            MachineGraphs.Body(new GraphStep("h", "HttpRequest") { Config = new Dictionary<string, object?> { ["Url"] = url, ["Method"] = "GET" } }),
            MachineGraphs.Body(new GraphStep("caught", "recording")),
            MachineGraphs.Body(new GraphStep("fin", "recording"))));
        var blocked = new RecordingBlocked();

        var run = await ReeveMachineChecks.RecordAsync("http request in a try", effects => ReeveMachineWorlds.Build(graph, effects, Options(blocked)));
        var cut = await MachineHarness.CutAnywhereAsync(new MachineScenario(
            "http request in a try", () => ReeveMachineWorlds.Build(graph, new ReeveMachineEffects(), Options(new RecordingBlocked()))));

        cut.Cuts.Should().BeGreaterThan(0);
        run.Record.Outcome.Should().StartWith("completed:");
        run.Record.Steps.Should().ContainSingle(step => step.Contains("h|HttpRequest|", StringComparison.Ordinal))
            .Which.Should().Contain(sent == 1 ? "\"Success\":true" : "\"Success\":false");
        run.Record.Steps.Should().Contain(step => step.StartsWith("attempt 1: fin|", StringComparison.Ordinal));
        run.Effects.HttpRequests.Should().HaveCount(sent);
        blocked.Signals.Should().HaveCount(blockedSignals);
    }
}
