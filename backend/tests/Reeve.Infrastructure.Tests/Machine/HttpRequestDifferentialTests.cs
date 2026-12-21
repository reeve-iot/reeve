#pragma warning disable RWMACHINE001
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Tests.Security;
using Reeve.Tests.Shared;
using ReeveWorkflow.Machine.Testing;
using Xunit;

namespace Reeve.Infrastructure.Tests.Machine;

public sealed class HttpRequestDifferentialTests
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

    private static ReeveMachineWorldOptions Options(RecordingBlocked blocked) => new()
    {
        Mode = MachineLeafMode.Awaited,
        Configure = (services, _) =>
        {
            services.AddSingleton(TestEgressAllowlistProvider.GuardWith(new TestAllowlist { AllowedHosts = [AdmittedHost] }));
            services.AddSingleton<IBlockedEgressRecorder>(blocked);
            services.AddSingleton<IWorkflowHttpCallRecorder, WorkflowHttpCallRecorder>();
            services.AddSingleton<OpenEgressAlerts>();
        },
    };

    [Theory(Timeout = HangGuardMilliseconds)]
    [InlineData($"http://{AdmittedHost}/ok", 1, 0)]
    [InlineData("https://evil.example.com/x", 0, 1)]
    public async Task A_request_inside_a_try_is_sent_or_blocked_the_same_way_on_both_sides(string url, int sent, int blockedSignals)
    {
        var graph = MachineGraphs.Chain(MachineGraphs.TryCatch(
            "tc",
            MachineGraphs.Body(new GraphStep("h", "HttpRequest") { Config = new Dictionary<string, object?> { ["Url"] = url, ["Method"] = "GET" } }),
            MachineGraphs.Body(new GraphStep("caught", "recording")),
            MachineGraphs.Body(new GraphStep("fin", "recording"))));
        var blockedPerSide = new List<RecordingBlocked>();
        MachineWorld Build(ReeveMachineEffects effects)
        {
            var blocked = new RecordingBlocked();
            blockedPerSide.Add(blocked);
            return ReeveMachineWorlds.Build(graph, effects, Options(blocked));
        }

        var run = await ReeveMachineChecks.DifferentialAsync("http request in a try", Build);
        var cut = await MachineHarness.CutAnywhereAsync(new MachineScenario("http request in a try", () => Build(new ReeveMachineEffects())));

        ReeveMachineChecks.AssertWalk(run.Report);
        cut.Cuts.Should().BeGreaterThan(0);
        run.Machine.HttpRequests.Should().HaveCount(sent);
        run.OneX.HttpRequests.Should().HaveCount(sent);
        blockedPerSide[0].Signals.Should().HaveCount(blockedSignals);
        blockedPerSide[1].Signals.Should().HaveCount(blockedSignals);
    }
}
